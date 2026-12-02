// Ticket Runner: web app + worker. Tickets live in the app (fake Jira for the prototype); a run is queued by the Run
// button or by tagging a ticket "ready-for-test", and a worker hands it to the Claude tester (agent.js).
//   node src/server.js [config.json]
import fs from "node:fs";
import path from "node:path";
import http from "node:http";
import https from "node:https";
import { fileURLToPath } from "node:url";
import { Store } from "./store.js";
import { Envorch } from "./envorch.js";
import { runTicket } from "./agent.js";
import * as views from "./views.js";

const here = path.dirname(fileURLToPath(import.meta.url));
const configFile = process.argv[2] ?? path.join(here, "..", "config.json");
const config = {
  port: 8787, dataDir: path.join(here, "..", "data"), model: "claude-opus-5-5", effort: "medium", concurrency: 1,
  ...(fs.existsSync(configFile) ? JSON.parse(fs.readFileSync(configFile, "utf8").replace(/^\uFEFF/, "")) : {}),
};
config.anthropicKey ??= process.env.ANTHROPIC_API_KEY;
config.mcpUrl ??= process.env.MCP_URL;
config.mcpKey ??= process.env.MCP_KEY;
if (!config.anthropicKey || !config.mcpUrl || !config.mcpKey) {
  console.error("Needs anthropicKey, mcpUrl and mcpKey (config.json or ANTHROPIC_API_KEY / MCP_URL / MCP_KEY).");
  process.exit(2);
}

const store = new Store(config.dataDir, path.join(here, "..", "seed", "tickets.json"));
const envorch = new Envorch({ url: config.mcpUrl, key: config.mcpKey, insecure: !!config.mcpInsecure });
const log = (...a) => console.log(new Date().toISOString(), ...a);

// --- worker ---
const AUTO_TAG = "ready-for-test";
let active = 0;
function queue(ticket, trigger) {
  const run = store.newRun(ticket, trigger);
  log(`queued ${run.id} for ${ticket.id} (${trigger})`);
  setImmediate(pump);
  return run;
}
async function pump() {
  if (active >= config.concurrency) return;
  const next = store.runs().filter((r) => r.status === "queued").sort((a, b) => a.created.localeCompare(b.created))[0];
  if (!next) return;
  active++;
  log(`running ${next.id} (${next.ticketId})`);
  try { await runTicket({ run: next, store, envorch, config }); }
  catch (err) { next.status = "error"; next.error = String(err.message ?? err); store.saveRun(next); }
  finally { active--; log(`finished ${next.id}: ${next.status}`); setImmediate(pump); }
}
// Tagged tickets: queue once per edit (a ticket saved with the tag after its last run gets a new run).
setInterval(() => {
  const runs = store.runs();
  for (const t of store.tickets()) {
    if (!(t.tags || []).includes(AUTO_TAG)) continue;
    const last = runs.find((r) => r.ticketId === t.id);
    if (!last || (last.created < t.updated && !["queued", "running"].includes(last.status))) queue(t, "tag");
  }
}, 5000);
// A run left "running" by a restart can't resume: mark it so.
for (const r of store.runs().filter((r) => r.status === "running")) { r.status = "error"; r.error = "The runner restarted during this run."; store.saveRun(r); }
setImmediate(pump);

// --- web ---
async function body(req) {
  let raw = "";
  for await (const c of req) raw += c;
  return Object.fromEntries(new URLSearchParams(raw));
}
function send(res, status, html, type = "text/html; charset=utf-8") { res.writeHead(status, { "Content-Type": type }); res.end(html); }
const redirect = (res, to) => { res.writeHead(303, { Location: to }); res.end(); };
function ticketFrom(form, existing) {
  const t = existing ?? { id: store.nextTicketId() };
  for (const k of ["title", "customer", "build", "fixedIn", "setup", "steps", "expected", "description"]) t[k] = (form[k] ?? "").trim();
  t.tags = (form.tags ?? "").split(",").map((x) => x.trim()).filter(Boolean);
  return t;
}

// Optional login: a password-only page that sets a signed cookie for 30 days. /healthz stays open.
import { createHmac, timingSafeEqual } from "node:crypto";
const COOKIE = "tr_session";
const sessionToken = () => createHmac("sha256", String(config.password)).update("ticket-runner-session").digest("hex");
function signedIn(req) {
  if (!config.password) return true;
  const c = (req.headers.cookie ?? "").split(";").map((x) => x.trim()).find((x) => x.startsWith(COOKIE + "="));
  if (!c) return false;
  const got = Buffer.from(c.slice(COOKIE.length + 1)), want = Buffer.from(sessionToken());
  return got.length === want.length && timingSafeEqual(got, want);
}
function passwordMatches(given) {
  const a = Buffer.from(String(given ?? "")), b = Buffer.from(String(config.password));
  return a.length === b.length && timingSafeEqual(a, b);
}

async function handle(req, res) {
  const url = new URL(req.url, "http://x");
  if (url.pathname === "/login") {
    if (req.method === "POST") {
      const form = await body(req);
      if (passwordMatches(form.password)) {
        res.writeHead(303, { Location: "/", "Set-Cookie": `${COOKIE}=${sessionToken()}; Path=/; Max-Age=2592000; HttpOnly; Secure; SameSite=Lax` });
        return res.end();
      }
      return send(res, 401, views.loginPage("That password didn't work. Try again."));
    }
    return send(res, 200, views.loginPage());
  }
  if (url.pathname !== "/healthz" && !signedIn(req)) return redirect(res, "/login");
  const p = url.pathname.split("/").filter(Boolean);
  if (req.method === "GET") {
    if (p.length === 0) return send(res, 200, views.home(store.tickets(), store.runs()));
    if (p[0] === "runs" && p.length === 1) return send(res, 200, views.runsPage(store.runs()));
    if (p[0] === "tickets" && p[1] === "new") return send(res, 200, views.ticketForm(null));
    if (p[0] === "tickets" && p.length === 2) {
      const t = store.ticket(p[1]);
      return t ? send(res, 200, views.ticketForm(t, store.runs().filter((r) => r.ticketId === t.id))) : send(res, 404, "No such ticket");
    }
    if (p[0] === "runs" && p.length === 2) { const r = store.run(p[1]); return r ? send(res, 200, views.runPage(r)) : send(res, 404, "No such run"); }
    if (p[0] === "runs" && p[2] === "shots" && p.length === 4 && /^\d+\.png$/.test(p[3])) {
      const f = path.join(store.runDir(path.basename(p[1])), "shots", p[3]);
      return fs.existsSync(f) ? send(res, 200, fs.readFileSync(f), "image/png") : send(res, 404, "No such screenshot");
    }
    if (p[0] === "runs" && p[2] === "prints" && p.length === 4 && /^[\w.-]+$/.test(p[3])) {
      const f = path.join(store.runDir(path.basename(p[1])), "prints", p[3]);
      if (!fs.existsSync(f)) return send(res, 404, "No such print");
      return send(res, 200, fs.readFileSync(f), p[3].endsWith(".pdf") ? "application/pdf" : p[3].endsWith(".png") ? "image/png" : "text/plain; charset=utf-8");
    }
    if (p[0] === "api" && p[1] === "runs" && p[2]) { const r = store.run(p[2]); return send(res, r ? 200 : 404, JSON.stringify(r), "application/json"); }
    if (p[0] === "healthz") return send(res, 200, '{"status":"ok"}', "application/json");
  }
  if (req.method === "POST") {
    const form = await body(req);
    if (p[0] === "tickets" && p.length === 1) { const t = store.saveTicket(ticketFrom(form)); return redirect(res, `/tickets/${t.id}`); }
    if (p[0] === "tickets" && p.length === 2) {
      const t = store.ticket(p[1]); if (!t) return send(res, 404, "No such ticket");
      store.saveTicket(ticketFrom(form, t)); return redirect(res, `/tickets/${t.id}`);
    }
    if (p[0] === "tickets" && p[2] === "run") {
      const t = store.ticket(p[1]); if (!t) return send(res, 404, "No such ticket");
      const r = queue(t, "manual"); return redirect(res, `/runs/${r.id}`);
    }
    if (p[0] === "runs" && p[2] === "review") {
      const r = store.run(p[1]); if (!r) return send(res, 404, "No such run");
      r.status = form.decision === "approve" ? "approved" : "rejected";
      r.review = { by: config.reviewer ?? "tester", at: new Date().toISOString(), decision: form.decision, note: form.note ?? "" };
      store.saveRun(r); return redirect(res, `/runs/${r.id}`);
    }
  }
  send(res, 404, views.layout("Not found", "<h1>Not found</h1>"));
}

const handler = (req, res) => handle(req, res).catch((err) => { log("error", err); send(res, 500, "Something went wrong: " + String(err.message ?? err)); });
const server = config.pfx
  ? https.createServer({ pfx: fs.readFileSync(config.pfx), passphrase: config.pfxPassword }, handler)
  : http.createServer(handler);
server.listen(config.port, () => log(`Ticket Runner on ${config.pfx ? "https" : "http"}://0.0.0.0:${config.port} (model ${config.model})`));
