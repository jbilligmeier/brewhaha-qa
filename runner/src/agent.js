// The Claude tester: a manual tool-use loop (Anthropic SDK) with envorch tools (environments, SQL) and browser tools
// (Playwright). Every step is recorded on the run as it happens: Claude's notes, each tool call with its input and
// result, and screenshots. The run ends when Claude calls submit_verdict; environments it made are always deleted.
import fs from "node:fs";
import path from "node:path";
import Anthropic from "@anthropic-ai/sdk";
import { chromium } from "playwright";

const PRICES = { // $ per million tokens: input, output, cache read, cache write (5 min)
  "claude-opus-5-5": [4, 20, 0.2, 5],
  "claude-opus-5": [5, 25, 0.5, 6.25],
  "claude-sonnet-5-5": [2, 10, 0.1, 2.5],
  "claude-opus-4-8": [5, 25, 0.5, 6.25],
};
const MAX_TURNS = 60;
const TEXT_LIMIT = 6000;

const SYSTEM = `You are a meticulous QA tester for Brewhaha, an ERP system. Here you test Brewhaha, a stand-in with the
same shape. You get one ticket and must verify it with evidence a human reviewer will check.

Tools: envorch tools make private test environments (a copy of one customer's databases plus a running app on its
own URL) and run SQL in them; browser tools drive the app like a person would. Each environment is isolated; create
as many as the test needs and they are deleted for you at the end.

How to test a ticket:
1. Read it and decide the customer, the build the problem was reported on, and the build with the fix (the ticket may
   name them, or you infer them; list_customers shows what exists). Write a short plan.
2. Reproduce on the reported build first: create an environment, set up data if the ticket needs it (prefer the app's
   own pages; use run_sql to inspect or stage data), then follow the steps in the browser.
3. Verify on the fixed build: a second environment, the same steps, the same data.
4. At every check, take a browser_screenshot whose caption states the check. The screenshot verdict says whether the
   check achieved its purpose: on the reported build, seeing the bug is success ("pass", caption starting "Bug
   reproduced:"); not seeing it is "info" ("Not reproduced:"). On the fixed build, correct behaviour is "pass" and the
   bug still showing is "fail". Highlight the exact fields you compared: ok=false on a wrong value, with note
   "expected X". Work out expected values yourself (for money: show the arithmetic) rather than trusting the app.
5. Call submit_verdict once, at the end. "pass" = the fix is verified: the problem reproduces on the reported build
   (or the ticket's expected behaviour is shown) and is gone on the fixed build. "fail" = the fix doesn't hold.
   "inconclusive" = you couldn't reproduce the problem or couldn't test it; say why. Never claim more than your
   evidence shows.

App guide (Brewhaha): nav links Home, Parts, Orders, Customers, Tax rates. /parts lists parts (#parts table); build
3.14.1 shows a green "fixed" label (#fixed-label). /customers (custno, name, ship-to state, tax exempt). /taxrates
(state, rate, whether shipping is taxable). /orders lists orders; /orders/new is the New order form: #custid
(options read like "C100 Lone Star Paint Supply (TX)"), #ship_state (blank = customer's state), #part1..#part5 with
#qty1..#qty5 (options read like "ACM-001: ... (15.25)"), #discount_pct, #shipping, button #save-order. A saved order
page shows #subtotal, #discount, #shipping, #taxable, #tax-rate, #tax, #total, and two buttons: #print-invoice (prints
the invoice to the user's default printer) and #print-label (prints a shipping label as ZPL; you get its code and a rendered image); #print-message says
where it went. Each environment has its own capture printers, so prints land as files: list_print_output shows them
(a few seconds after printing) and get_print_output gives you a PDF to read or a label's ZPL code. SQL tables in the company database:
parts, customers, taxrates, orders, orderlines, settings. Money rounds to the cent, half away from zero.

Be efficient: don't repeat steps without reason, and keep notes short.`;

const TOOLS = [
  { name: "list_customers", description: "List customers that have test data, with their build and the builds environments can be made at.",
    input_schema: { type: "object", properties: {}, additionalProperties: false } },
  { name: "create_environment", description: "Create a private test environment for a customer at a build. Returns id, url, databases and timings. About 3 seconds.",
    input_schema: { type: "object", properties: { customer: { type: "string" }, build: { type: "string", description: "e.g. 3.14.0" } },
      required: ["customer", "build"], additionalProperties: false } },
  { name: "run_sql", description: "Run SQL in one environment's databases (company database unless database is 'system' or 'docs'). Returns up to 200 rows per result set.",
    input_schema: { type: "object", properties: { id: { type: "string" }, sql: { type: "string" }, database: { type: "string" } },
      required: ["id", "sql"], additionalProperties: false } },
  { name: "reset_environment", description: "Roll an environment's databases back to how they were when it was created.",
    input_schema: { type: "object", properties: { id: { type: "string" } }, required: ["id"], additionalProperties: false } },
  { name: "list_print_output", description: "List what an environment has printed (invoices as PDFs, labels as ZPL), oldest first. Prints show up a few seconds after you print.",
    input_schema: { type: "object", properties: { id: { type: "string" } }, required: ["id"], additionalProperties: false } },
  { name: "get_print_output", description: "Get one printed file by name from list_print_output. You see a PDF as a document and a label as its ZPL code.",
    input_schema: { type: "object", properties: { id: { type: "string" }, file: { type: "string" } }, required: ["id", "file"], additionalProperties: false } },
  { name: "browser_goto", description: "Open a URL (an environment's url plus a path, e.g. https://host:9000/parts). Returns the page title and visible text.",
    input_schema: { type: "object", properties: { url: { type: "string" } }, required: ["url"], additionalProperties: false } },
  { name: "browser_fill", description: "Type a value into an input (CSS selector).",
    input_schema: { type: "object", properties: { selector: { type: "string" }, value: { type: "string" } }, required: ["selector", "value"], additionalProperties: false } },
  { name: "browser_select", description: "Choose the option of a <select> whose visible text contains option_text.",
    input_schema: { type: "object", properties: { selector: { type: "string" }, option_text: { type: "string" } }, required: ["selector", "option_text"], additionalProperties: false } },
  { name: "browser_click", description: "Click an element (CSS selector, or text=Visible text). Waits for any navigation. Returns the page's visible text afterwards.",
    input_schema: { type: "object", properties: { selector: { type: "string" } }, required: ["selector"], additionalProperties: false } },
  { name: "browser_read", description: "Read the visible text of the page, or of one element.",
    input_schema: { type: "object", properties: { selector: { type: "string" } }, additionalProperties: false } },
  { name: "browser_screenshot", description: "Take an evidence screenshot. Adds a banner with the caption (green pass, red fail, blue info) and outlines highlighted elements with their notes. You also see the image.",
    input_schema: { type: "object", properties: {
      caption: { type: "string" }, verdict: { type: "string", enum: ["pass", "fail", "info"] },
      highlights: { type: "array", items: { type: "object", properties: { selector: { type: "string" }, ok: { type: "boolean" }, note: { type: "string" } }, required: ["selector"], additionalProperties: false } },
    }, required: ["caption", "verdict"], additionalProperties: false } },
  { name: "submit_verdict", description: "Finish the test with a verdict and the checks behind it. Call exactly once, last.",
    input_schema: { type: "object", properties: {
      verdict: { type: "string", enum: ["pass", "fail", "inconclusive"] },
      summary: { type: "string", description: "Two to four sentences a reviewer reads first." },
      checks: { type: "array", items: { type: "object", properties: {
        name: { type: "string" },
        purpose: { type: "string", enum: ["reproduce", "verify", "other"], description: "reproduce: show the reported problem on the reported build. verify: show correct behaviour on the fixed build. other: anything else." },
        build: { type: "string" }, expected: { type: "string", description: "The correct behaviour or value" }, actual: { type: "string" },
        passed: { type: "boolean", description: "Did the check achieve its purpose? reproduce: the problem showed up. verify: the behaviour was correct." },
        screenshot: { type: "integer", description: "Screenshot number from browser_screenshot, if any" },
      }, required: ["name", "purpose", "expected", "actual", "passed"], additionalProperties: false } },
    }, required: ["verdict", "summary", "checks"], additionalProperties: false } },
];

const KIND = (name) => name.startsWith("browser_") ? "web" : name === "run_sql" ? "sql" : name.includes("print_output") ? "print" : name === "submit_verdict" ? "verdict" : "env";
const clip = (s, n = TEXT_LIMIT) => (s.length > n ? s.slice(0, n) + `\n… (${s.length - n} more characters)` : s);

export async function runTicket({ run, store, envorch, config, onChange }) {
  const client = new Anthropic({ apiKey: config.anthropicKey });
  const shotsDir = path.join(store.runDir(run.id), "shots");
  const printsDir = path.join(store.runDir(run.id), "prints");
  fs.mkdirSync(printsDir, { recursive: true });
  run.prints ??= [];
  // Keep a printed file with the run's evidence (once per environment + file).
  const keepPrint = (envId, p) => {
    const name = `${envId}-${p.file}`;
    if (run.prints.some((x) => x.name === name)) return name;
    fs.writeFileSync(path.join(printsDir, name), p.kind === "pdf" ? Buffer.from(p.pdf_base64, "base64") : p.text);
    const image = p.png_base64 ? `${name}.png` : null;
    if (image) fs.writeFileSync(path.join(printsDir, image), Buffer.from(p.png_base64, "base64"));
    const env = run.environments.find((e) => e.id === envId);
    run.prints.push({ name, image, kind: p.kind, bytes: p.bytes, env: envId, build: env?.build ?? "", customer: env?.customer ?? "" });
    return name;
  };
  const started = Date.now();
  let shotNo = 0;
  const save = () => { store.saveRun(run); onChange?.(run); };
  const event = (e) => { run.events.push({ t: Math.round((Date.now() - started) / 100) / 10, ...e }); save(); return run.events[run.events.length - 1]; };
  // On the host, environment URLs use the public name; the browser reaches them on localhost instead.
  const local = (url) => (config.rewriteHost ? url.replace(`//${config.rewriteHost}:`, "//localhost:") : url);

  const browser = await chromium.launch();
  const context = await browser.newContext({ viewport: { width: 1100, height: 760 }, deviceScaleFactor: 1.5, ignoreHTTPSErrors: true });
  const page = await context.newPage();
  page.setDefaultTimeout(20_000);
  const visibleText = async (selector) => clip((await page.locator(selector || "body").first().innerText()).trim());

  async function screenshot({ caption, verdict, highlights = [] }) {
    await page.evaluate(({ caption, verdict, highlights }) => {
      const colors = { pass: "#1a7f37", fail: "#cf222e", info: "#0969da" };
      const c = colors[verdict] ?? colors.info;
      const b = document.createElement("div");
      b.setAttribute("data-evidence", "1");
      b.style.cssText = `background:${c};color:#fff;font:600 16px "Segoe UI",Arial,sans-serif;padding:10px 14px;position:relative;z-index:9999`;
      b.textContent = `${verdict.toUpperCase()}: ${caption}`;
      document.body.prepend(b);
      for (const h of highlights) {
        const el = document.querySelector(h.selector);
        if (!el) continue;
        const hc = h.ok === false ? colors.fail : h.ok === true ? colors.pass : colors.info;
        el.setAttribute("data-evidence-outline", el.style.outline || "none");
        el.style.outline = `3px solid ${hc}`; el.style.outlineOffset = "2px";
        if (h.note) {
          const t = document.createElement("span");
          t.setAttribute("data-evidence", "1");
          t.textContent = ` ${h.ok === false ? "✗" : h.ok === true ? "✓" : "•"} ${h.note}`;
          t.style.cssText = `color:${hc};font:600 13px "Segoe UI",Arial,sans-serif;margin-left:8px`;
          el.appendChild(t);
        }
      }
    }, { caption, verdict, highlights });
    const file = `${String(++shotNo).padStart(2, "0")}.png`;
    const png = await page.screenshot({ path: path.join(shotsDir, file), fullPage: true });
    await page.evaluate(() => {
      document.querySelectorAll("[data-evidence]").forEach((e) => e.remove());
      document.querySelectorAll("[data-evidence-outline]").forEach((e) => {
        const o = e.getAttribute("data-evidence-outline"); e.style.outline = o === "none" ? "" : o; e.removeAttribute("data-evidence-outline");
      });
    });
    return { no: shotNo, file, png };
  }

  async function execute(name, input) {
    switch (name) {
      case "list_customers": return await envorch.call("list_customers");
      case "create_environment": {
        const r = await envorch.call("create_environment", { customer: input.customer, build: input.build });
        run.environments.push({ id: r.id, customer: r.customer, build: r.build, url: r.url });
        return r;
      }
      case "run_sql": return await envorch.call("run_sql", input);
      case "list_print_output": return await envorch.call("list_print_output", input);
      case "reset_environment": return await envorch.call("reset_environment", input);
      case "browser_goto": {
        await page.goto(local(input.url), { waitUntil: "load" });
        return `Title: ${await page.title()}\n\n${await visibleText()}`;
      }
      case "browser_fill": await page.fill(input.selector, input.value); return "ok";
      case "browser_select": {
        const value = await page.$eval(input.selector, (el, t) => {
          const o = [...el.options].find((x) => x.textContent.toLowerCase().includes(t.toLowerCase()));
          return o ? o.value : null;
        }, input.option_text);
        if (value === null) throw new Error(`No option containing "${input.option_text}" in ${input.selector}`);
        await page.selectOption(input.selector, value);
        return `selected "${input.option_text}"`;
      }
      case "browser_click": {
        await Promise.all([page.waitForLoadState("load"), page.click(input.selector)]);
        await page.waitForLoadState("load");
        return `Now at ${page.url().replace("//localhost:", `//${config.rewriteHost ?? "localhost"}:`)}\n\n${await visibleText()}`;
      }
      case "browser_read": return await visibleText(input.selector);
      default: throw new Error(`Unknown tool ${name}`);
    }
  }

  const messages = [{ role: "user", content: ticketPrompt(run.ticket) }];
  run.status = "running"; run.startedAt = new Date().toISOString(); run.model = config.model;
  event({ kind: "note", title: "Run started", text: `Model ${config.model}. Ticket ${run.ticket.id}: ${run.ticket.title}` });

  try {
    for (let turn = 0; turn < MAX_TURNS && !run.verdict; turn++) {
      const response = await client.beta.messages.create({
        model: config.model,
        max_tokens: 16000,
        betas: ["server-side-fallback-2026-07-01"],
        fallbacks: "default",
        thinking: { type: "adaptive", display: "summarized" },
        output_config: { effort: config.effort ?? "medium" },
        cache_control: { type: "ephemeral" },
        system: SYSTEM,
        tools: TOOLS,
        messages,
      });
      addUsage(run, response);
      for (const b of response.content) {
        if (b.type === "thinking" && b.thinking?.trim()) event({ kind: "thinking", text: b.thinking.trim() });
        if (b.type === "text" && b.text.trim()) event({ kind: "text", text: b.text.trim() });
      }
      if (response.stop_reason === "refusal") throw new Error(`The model declined to continue (${response.stop_details?.category ?? "no category"}).`);
      messages.push({ role: "assistant", content: response.content });
      const uses = response.content.filter((b) => b.type === "tool_use");
      if (uses.length === 0) {
        // Ended without a verdict: ask once more (forced tool choice isn't available on this model).
        messages.push({ role: "user", content: "Please finish by calling submit_verdict with your verdict and checks." });
        continue;
      }
      const results = [];
      for (const u of uses) {
        const kind = KIND(u.name);
        const t0 = Date.now();
        if (u.name === "submit_verdict") {
          run.verdict = u.input;
          event({ kind: "verdict", tool: u.name, input: u.input });
          results.push({ type: "tool_result", tool_use_id: u.id, content: "Verdict recorded." });
          continue;
        }
        if (u.name === "get_print_output") {
          try {
            const p = await envorch.call("get_print_output", u.input);
            const saved = keepPrint(u.input.id, p);
            event({ kind: "print", tool: u.name, input: u.input, saved, image: p.png_base64 ? `${saved}.png` : null, printKind: p.kind, output: p.kind === "zpl" ? p.text : `PDF, ${p.bytes} bytes`, ms: Date.now() - t0 });
            results.push({ type: "tool_result", tool_use_id: u.id, content: p.kind === "pdf"
              ? [{ type: "text", text: `${u.input.file} (PDF, ${p.bytes} bytes):` },
                 { type: "document", source: { type: "base64", media_type: "application/pdf", data: p.pdf_base64 } }]
              : [{ type: "text", text: `${u.input.file} (ZPL label code):\n${p.text}` },
                 ...(p.png_base64 ? [{ type: "text", text: "The same label rendered as an image on the host (close to a Zebra printer, fonts approximate):" },
                   { type: "image", source: { type: "base64", media_type: "image/png", data: p.png_base64 } }] : [])] });
          } catch (err) {
            event({ kind: "print", tool: u.name, input: u.input, error: String(err.message ?? err), ms: Date.now() - t0 });
            results.push({ type: "tool_result", tool_use_id: u.id, is_error: true, content: String(err.message ?? err) });
          }
          continue;
        }
        if (u.name === "browser_screenshot") {
          try {
            const s = await screenshot(u.input);
            event({ kind: "web", tool: u.name, input: u.input, shot: s.file, shotNo: s.no, ms: Date.now() - t0 });
            results.push({ type: "tool_result", tool_use_id: u.id, content: [
              { type: "text", text: `Screenshot ${s.no} saved.` },
              { type: "image", source: { type: "base64", media_type: "image/png", data: s.png.toString("base64") } },
            ] });
          } catch (err) {
            event({ kind: "web", tool: u.name, input: u.input, error: String(err.message ?? err), ms: Date.now() - t0 });
            results.push({ type: "tool_result", tool_use_id: u.id, is_error: true, content: String(err.message ?? err) });
          }
          continue;
        }
        try {
          const out = await execute(u.name, u.input);
          const text = typeof out === "string" ? out : JSON.stringify(out, null, 1);
          event({ kind, tool: u.name, input: u.input, output: clip(text, 20000), ms: Date.now() - t0 });
          results.push({ type: "tool_result", tool_use_id: u.id, content: clip(text) });
        } catch (err) {
          const msg = String(err.message ?? err);
          event({ kind, tool: u.name, input: u.input, error: msg, ms: Date.now() - t0 });
          results.push({ type: "tool_result", tool_use_id: u.id, is_error: true, content: msg });
        }
      }
      messages.push({ role: "user", content: results });
    }
    run.status = run.verdict ? "needs_review" : "error";
    if (!run.verdict) run.error = `No verdict after ${MAX_TURNS} turns.`;
  } catch (err) {
    run.status = "error";
    run.error = err instanceof Anthropic.APIError ? `Claude API error ${err.status}: ${err.message}` : String(err.message ?? err);
    event({ kind: "error", text: run.error });
  } finally {
    await browser.close().catch(() => {});
    // Keep every print each environment made, not only the ones Claude opened, before the environments go.
    for (const e of run.environments) {
      try {
        for (const f of await envorch.call("list_print_output", { id: e.id }))
          keepPrint(e.id, await envorch.call("get_print_output", { id: e.id, file: f.file }));
      } catch { /* environment already gone */ }
    }
    for (const e of run.environments) {
      try { await envorch.call("delete_environment", { id: e.id }); e.deleted = true; } catch { e.deleted = false; }
    }
    run.finishedAt = new Date().toISOString();
    run.seconds = Math.round((Date.now() - started) / 1000);
    event({ kind: "note", title: "Run finished", text: `Status ${run.status}. Environments deleted: ${run.environments.filter((e) => e.deleted).length} of ${run.environments.length}.` });
  }
  return run;
}

function addUsage(run, response) {
  const u = response.usage ?? {};
  const p = PRICES[response.model] ?? PRICES["claude-opus-5-5"];
  const input = u.input_tokens ?? 0, output = u.output_tokens ?? 0;
  const cacheRead = u.cache_read_input_tokens ?? 0, cacheWrite = u.cache_creation_input_tokens ?? 0;
  run.usage.input += input; run.usage.output += output; run.usage.cacheRead += cacheRead; run.usage.cacheWrite += cacheWrite;
  run.usage.usd += (input * p[0] + output * p[1] + cacheRead * p[2] + cacheWrite * p[3]) / 1e6;
  if (response.model && response.model !== run.model) run.servedBy = response.model;
}

function ticketPrompt(t) {
  const lines = [`Ticket ${t.id}: ${t.title}`];
  for (const [k, label] of [["customer", "Customer"], ["build", "Reported on build"], ["fixedIn", "Fixed in build"],
    ["setup", "Setup"], ["steps", "Steps"], ["expected", "Expected result"], ["description", "Description"]]) {
    if (t[k]?.toString().trim()) lines.push(`\n${label}:\n${t[k].toString().trim()}`);
  }
  lines.push("\nTest this ticket and submit your verdict.");
  return lines.join("\n");
}
