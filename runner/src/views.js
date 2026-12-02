// Server-rendered pages. Plain HTML + a little CSS; no build step.
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const ago = (iso) => {
  if (!iso) return "";
  const s = Math.round((Date.now() - Date.parse(iso)) / 1000);
  return s < 60 ? `${s}s ago` : s < 3600 ? `${Math.round(s / 60)} min ago` : s < 86400 ? `${Math.round(s / 3600)} h ago` : new Date(iso).toLocaleDateString();
};
const STATUS = {
  queued: ["Queued", "muted"], running: ["Running", "info"], needs_review: ["Needs review", "warn"],
  approved: ["Approved", "ok"], rejected: ["Rejected", "bad"], error: ["Error", "bad"],
};
const VERDICT = { pass: ["Claude: pass", "ok"], fail: ["Claude: fail", "bad"], inconclusive: ["Claude: inconclusive", "warn"] };
export const pill = (status) => { const [t, c] = STATUS[status] ?? [status, "muted"]; return `<span class="pill ${c}">${esc(t)}</span>`; };
const verdictPill = (v) => { if (!v) return ""; const [t, c] = VERDICT[v.verdict] ?? [v.verdict, "muted"]; return `<span class="pill ${c}">${esc(t)}</span>`; };

const CSS = `
:root{--bg:#f5f6f8;--fg:#1c2128;--muted:#5d6672;--card:#fff;--line:#dde1e6;--accent:#2f5fd0;
--ok:#1a7f37;--ok-bg:#dcf3e2;--bad:#c0262d;--bad-bg:#fbe1e2;--warn:#9a6700;--warn-bg:#fff1c9;--info:#2f5fd0;--info-bg:#e2eafb;
--mono:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace;font-family:system-ui,-apple-system,"Segoe UI",sans-serif}
@media (prefers-color-scheme:dark){:root{--bg:#111418;--fg:#e6e9ed;--muted:#9aa3ae;--card:#191d23;--line:#2b3139;--accent:#7aa2f7;
--ok:#4ac26b;--ok-bg:#16301f;--bad:#f2777c;--bad-bg:#3a1a1c;--warn:#e3b341;--warn-bg:#352a10;--info:#7aa2f7;--info-bg:#1b2742}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font-size:15px;line-height:1.5}
header.top{background:var(--card);border-bottom:1px solid var(--line);padding:12px max(16px,3vw);display:flex;gap:18px;align-items:center;flex-wrap:wrap}
header.top b{font-size:17px}header.top a{color:var(--fg);text-decoration:none}header.top nav{display:flex;gap:14px}
main{padding:22px max(16px,3vw);max-width:1200px;margin:0 auto;display:grid;gap:22px}
h1{font-size:24px;margin:0}h2{font-size:17px;margin:0 0 10px}
.card{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:16px}
table{border-collapse:collapse;width:100%}td,th{text-align:left;padding:8px 10px;border-bottom:1px solid var(--line);vertical-align:top}
th{font-size:12px;text-transform:uppercase;letter-spacing:.04em;color:var(--muted);font-weight:600}
a{color:var(--accent)}.muted{color:var(--muted)}.mono{font-family:var(--mono);font-size:13px}
.pill{display:inline-block;padding:2px 9px;border-radius:999px;font-size:12px;font-weight:600;white-space:nowrap}
.pill.ok{color:var(--ok);background:var(--ok-bg)}.pill.bad{color:var(--bad);background:var(--bad-bg)}.pill.warn{color:var(--warn);background:var(--warn-bg)}
.pill.info{color:var(--info);background:var(--info-bg)}.pill.muted{color:var(--muted);background:var(--bg);border:1px solid var(--line)}
.tag{display:inline-block;font-size:12px;padding:1px 7px;border-radius:4px;background:var(--bg);border:1px solid var(--line);margin-right:4px}
button,.btn{font:inherit;font-weight:600;padding:7px 14px;border-radius:6px;border:1px solid var(--line);background:var(--card);color:var(--fg);cursor:pointer;text-decoration:none;display:inline-block}
button.primary,.btn.primary{background:var(--accent);border-color:var(--accent);color:#fff}button.ok{background:var(--ok);border-color:var(--ok);color:#fff}button.bad{background:var(--bad);border-color:var(--bad);color:#fff}
form.inline{display:inline}label{display:grid;gap:4px;font-weight:600;font-size:13px}
input,textarea,select{font:inherit;font-weight:400;padding:8px;border:1px solid var(--line);border-radius:6px;background:var(--bg);color:var(--fg);width:100%}
textarea{min-height:90px;font-size:14px}.grid2{display:grid;grid-template-columns:repeat(auto-fit,minmax(220px,1fr));gap:12px}
.row{display:flex;gap:10px;align-items:center;flex-wrap:wrap}.stats{display:flex;gap:22px;flex-wrap:wrap}.stats div{display:grid}.stats b{font-size:18px}
.timeline{display:grid;gap:10px}.ev{border:1px solid var(--line);border-left:4px solid var(--line);border-radius:6px;background:var(--card);padding:10px 12px;min-width:0}
.ev.web{border-left-color:#8250df}.ev.sql{border-left-color:#bf8700}.ev.env{border-left-color:var(--info)}.ev.thinking,.ev.text{border-left-color:var(--muted)}
.ev.verdict{border-left-color:var(--ok)}.ev.print{border-left-color:#1f883d}.ev.error{border-left-color:var(--bad)}
.ev .h{display:flex;gap:8px;align-items:baseline;flex-wrap:wrap}.ev .k{font-size:11px;font-weight:700;letter-spacing:.06em;text-transform:uppercase;color:var(--muted)}
.ev pre{background:var(--bg);border:1px solid var(--line);border-radius:4px;padding:8px;overflow:auto;max-height:280px;font-family:var(--mono);font-size:12.5px;margin:6px 0 0;white-space:pre-wrap;word-break:break-word}
.ev .note{white-space:pre-wrap;margin-top:4px}.shot{margin-top:8px}.shot img{max-width:100%;border:1px solid var(--line);border-radius:4px;display:block}
.shots{display:grid;grid-template-columns:repeat(auto-fill,minmax(220px,1fr));gap:12px}.shots figure{margin:0}.shots img{width:100%;border:1px solid var(--line);border-radius:4px}
.shots figcaption{font-size:12px;color:var(--muted);margin-top:4px}
.filters{display:flex;gap:8px;flex-wrap:wrap}.filters label{display:flex;gap:6px;align-items:center;font-weight:400;font-size:14px}.filters input{width:auto}
details summary{cursor:pointer;color:var(--muted);font-size:13px}
details.evidence summary{color:var(--accent);font-size:14px}details.evidence img{display:block;width:min(420px,70vw);margin:8px 0 4px;border:1px solid var(--line);border-radius:4px}
details.evidence a{font-size:13px}
img.label{max-width:420px;width:100%;border:1px solid var(--line);border-radius:4px;background:#fff;margin-top:6px;display:block}`;

export function layout(title, body, { refresh } = {}) {
  return `<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>${esc(title)} · Ticket Runner</title>${refresh ? `<meta http-equiv="refresh" content="${refresh}">` : ""}<style>${CSS}</style></head>
<body><header class="top"><b><a href="/">Ticket Runner</a></b><nav><a href="/">Tickets</a><a href="/runs">Runs</a><a href="/tickets/new">New ticket</a></nav>
<span class="muted" style="margin-left:auto;font-size:13px">Claude tests tickets in envorch environments</span></header><main>${body}</main></body></html>`;
}

export function home(tickets, runs) {
  const last = (id) => runs.find((r) => r.ticketId === id);
  return layout("Tickets", `
<div class="row"><h1>Tickets</h1><a class="btn primary" href="/tickets/new" style="margin-left:auto">New ticket</a></div>
<p class="muted" style="margin:-12px 0 0">Click Run, or tag a ticket <span class="tag">ready-for-test</span> and it's picked up automatically.</p>
<div class="card" style="padding:0;overflow-x:auto"><table><tr><th>Ticket</th><th>Customer</th><th>Builds</th><th>Tags</th><th>Last run</th><th></th></tr>
${tickets.map((t) => { const r = last(t.id); return `<tr><td><a href="/tickets/${esc(t.id)}"><b>${esc(t.id)}</b></a> ${esc(t.title)}</td>
<td>${esc(t.customer || "—")}</td><td class="mono">${esc(t.build || "?")} → ${esc(t.fixedIn || "?")}</td><td>${(t.tags || []).map((x) => `<span class="tag">${esc(x)}</span>`).join("")}</td>
<td>${r ? `<a href="/runs/${r.id}">${pill(r.status)}</a> ${verdictPill(r.verdict)} <span class="muted">${ago(r.created)}</span>` : '<span class="muted">never</span>'}</td>
<td><form class="inline" method="post" action="/tickets/${esc(t.id)}/run"><button>Run</button></form></td></tr>`; }).join("")}
</table></div>
<h2>Recent runs</h2>${runsTable(runs.slice(0, 10))}`, { refresh: runs.some((r) => r.status === "running" || r.status === "queued") ? 5 : 0 });
}

export function runsPage(runs) {
  return layout("Runs", `<h1>Runs</h1>${runsTable(runs)}`, { refresh: runs.some((r) => r.status === "running" || r.status === "queued") ? 5 : 0 });
}

function runsTable(runs) {
  if (!runs.length) return '<p class="muted">No runs yet.</p>';
  return `<div class="card" style="padding:0;overflow-x:auto"><table><tr><th>Run</th><th>Ticket</th><th>Status</th><th>Verdict</th><th>Duration</th><th>Cost</th><th>Started</th></tr>
${runs.map((r) => `<tr><td><a class="mono" href="/runs/${r.id}">${r.id}</a></td><td><b>${esc(r.ticketId)}</b> ${esc(r.ticketTitle)}</td><td>${pill(r.status)}</td>
<td>${verdictPill(r.verdict)}</td><td>${r.seconds ? `${Math.floor(r.seconds / 60)}m ${r.seconds % 60}s` : ""}</td><td>$${r.usage.usd.toFixed(2)}</td><td class="muted">${ago(r.created)} · ${esc(r.trigger)}</td></tr>`).join("")}
</table></div>`;
}

export function ticketForm(t, runs = []) {
  const isNew = !t;
  t = t ?? { id: "", title: "", tags: [] };
  const f = (name, label, rows) => rows
    ? `<label>${label}<textarea name="${name}" rows="${rows}">${esc(t[name])}</textarea></label>`
    : `<label>${label}<input name="${name}" value="${esc(t[name])}"></label>`;
  return layout(isNew ? "New ticket" : t.id, `
<h1>${isNew ? "New ticket" : `${esc(t.id)} <span class="muted" style="font-weight:400">${esc(t.title)}</span>`}</h1>
<form class="card" method="post" action="${isNew ? "/tickets" : `/tickets/${esc(t.id)}`}" style="display:grid;gap:12px">
${f("title", "Title")}
<div class="grid2">${f("customer", "Customer (optional)")}${f("build", "Reported on build (optional)")}${f("fixedIn", "Fixed in build (optional)")}
<label>Tags (comma separated)<input name="tags" value="${esc((t.tags || []).join(", "))}" placeholder="ready-for-test"></label></div>
<p class="muted" style="margin:0">Fill in the template fields, or just write the ticket in Description the way it came in. Claude works with either.</p>
${f("setup", "Setup", 3)}${f("steps", "Steps", 5)}${f("expected", "Expected result", 3)}${f("description", "Description (free text)", 5)}
<div class="row"><button class="primary">${isNew ? "Create ticket" : "Save"}</button>${isNew ? "" : `<span class="muted">Saving with the <span class="tag">ready-for-test</span> tag queues a run.</span>`}</div>
</form>
${isNew ? "" : `<div class="row"><h2 style="margin:0">Runs</h2><form class="inline" method="post" action="/tickets/${esc(t.id)}/run"><button class="primary">Run now</button></form></div>${runsTable(runs)}`}`);
}

// A check's result pill. Reproducing the reported bug counts as success. Runs from before checks had a purpose:
// a failed check on the reported build was a reproduction.
function checkPill(c, run) {
  let purpose = c.purpose, ok = c.passed;
  if (!purpose) {
    // Older runs: "passed" meant "matched the correct value", so on a reproduction check a miss means reproduced.
    purpose = /reproduc/i.test(c.name) ? "reproduce" : "verify";
    if (purpose === "reproduce") ok = !c.passed;
  }
  if (purpose === "reproduce") return ok ? '<span class="pill ok">bug reproduced</span>' : '<span class="pill warn">not reproduced</span>';
  if (purpose === "verify") return ok ? '<span class="pill ok">fixed</span>' : '<span class="pill bad">still broken</span>';
  return ok ? '<span class="pill ok">as expected</span>' : '<span class="pill bad">not as expected</span>';
}

export function runPage(run) {
  const live = run.status === "running" || run.status === "queued";
  const v = run.verdict;
  const shots = run.events.filter((e) => e.shot);
  const ev = (e) => {
    const head = (k, title, extra = "") => `<div class="h"><span class="k">${k}</span><b>${title}</b><span class="muted" style="margin-left:auto;font-size:12px">${e.ms ? `${(e.ms / 1000).toFixed(1)}s · ` : ""}+${e.t}s</span>${extra}</div>`;
    switch (e.kind) {
      case "thinking": return `<div class="ev thinking">${head("Claude thinking", "")}<div class="note muted">${esc(e.text)}</div></div>`;
      case "text": return `<div class="ev text">${head("Claude", "")}<div class="note">${esc(e.text)}</div></div>`;
      case "note": return `<div class="ev">${head("Runner", esc(e.title))}<div class="note muted">${esc(e.text)}</div></div>`;
      case "error": return `<div class="ev error">${head("Error", "")}<div class="note">${esc(e.text)}</div></div>`;
      case "verdict": return `<div class="ev verdict">${head("Verdict", esc(e.input.verdict))}<div class="note">${esc(e.input.summary)}</div></div>`;
      case "sql": return `<div class="ev sql">${head("SQL", `in ${esc(e.input.id)}${e.input.database ? ` (${esc(e.input.database)})` : ""}`)}<pre>${esc(e.input.sql)}</pre>
${e.error ? `<pre style="color:var(--bad)">${esc(e.error)}</pre>` : `<details><summary>Result</summary><pre>${esc(e.output)}</pre></details>`}</div>`;
      case "web": {
        const what = e.tool === "browser_goto" ? `Open ${esc(e.input.url)}` : e.tool === "browser_click" ? `Click ${esc(e.input.selector)}`
          : e.tool === "browser_fill" ? `Type “${esc(e.input.value)}” into ${esc(e.input.selector)}` : e.tool === "browser_select" ? `Choose “${esc(e.input.option_text)}” in ${esc(e.input.selector)}`
          : e.tool === "browser_read" ? `Read ${esc(e.input.selector || "page")}` : `Screenshot ${e.shotNo ?? ""}: ${esc(e.input.caption)}`;
        return `<div class="ev web">${head("Web", what, e.input?.verdict ? ` <span class="pill ${e.input.verdict === "pass" ? "ok" : e.input.verdict === "fail" ? "bad" : "info"}">${esc(e.input.verdict)}</span>` : "")}
${e.error ? `<pre style="color:var(--bad)">${esc(e.error)}</pre>` : ""}${e.shot ? `<div class="shot"><a href="/runs/${run.id}/shots/${e.shot}" target="_blank"><img loading="lazy" src="/runs/${run.id}/shots/${e.shot}" alt=""></a></div>` : ""}
${e.output && e.tool !== "browser_fill" && e.tool !== "browser_select" ? `<details><summary>Page text</summary><pre>${esc(e.output)}</pre></details>` : ""}</div>`;
      }
      case "print": return `<div class="ev print">${head("Print", e.tool === "list_print_output" ? `List prints in ${esc(e.input.id)}` : `Open ${esc(e.input.file)}`)}
${e.error ? `<pre style="color:var(--bad)">${esc(e.error)}</pre>` : e.saved ? `<div class="note"><a href="/runs/${run.id}/prints/${esc(e.saved)}" target="_blank">${esc(e.saved)}</a></div>${e.image ? `<div class="shot"><img class="label" loading="lazy" src="/runs/${run.id}/prints/${esc(e.image)}" alt="Rendered label"></div>` : ""}${e.printKind === "zpl" ? `<details><summary>ZPL code</summary><pre>${esc(e.output)}</pre></details>` : ""}` : `<details><summary>Result</summary><pre>${esc(e.output)}</pre></details>`}</div>`;
      default: return `<div class="ev env">${head("Environment", esc(e.tool.replace(/_/g, " ")), "")}<pre>${esc(JSON.stringify(e.input))}</pre>
${e.error ? `<pre style="color:var(--bad)">${esc(e.error)}</pre>` : `<details><summary>Result</summary><pre>${esc(e.output)}</pre></details>`}</div>`;
    }
  };
  return layout(`Run ${run.id}`, `
<div class="row"><h1>${esc(run.ticketId)} <span class="muted" style="font-weight:400">${esc(run.ticketTitle)}</span></h1></div>
<div class="card"><div class="stats">
<div><span class="muted">Status</span>${pill(run.status)}</div><div><span class="muted">Claude's verdict</span>${verdictPill(v) || '<span class="muted">—</span>'}</div>
<div><span class="muted">Duration</span><b>${run.seconds ? `${Math.floor(run.seconds / 60)}m ${run.seconds % 60}s` : live ? "running…" : "—"}</b></div>
<div><span class="muted">Cost</span><b>$${run.usage.usd.toFixed(2)}</b></div><div><span class="muted">Screenshots</span><b>${shots.length}</b></div>
<div><span class="muted">SQL / web steps</span><b>${run.events.filter((e) => e.kind === "sql").length} / ${run.events.filter((e) => e.kind === "web").length}</b></div>
<div><span class="muted">Model</span><b class="mono">${esc(run.servedBy || run.model || "")}</b></div></div>
${run.error ? `<p style="color:var(--bad)">${esc(run.error)}</p>` : ""}</div>
${v ? `<div class="card"><h2>Claude's verdict: ${esc(v.verdict)}</h2><p style="margin-top:0">${esc(v.summary)}</p>
<div style="overflow-x:auto"><table><tr><th>Check</th><th>Build</th><th>Correct value</th><th>Actual</th><th>Result</th><th>Evidence</th></tr>
${(v.checks || []).map((c) => `<tr><td>${esc(c.name)}</td><td class="mono">${esc(c.build || "")}</td><td>${esc(c.expected)}</td><td>${esc(c.actual)}</td>
<td>${checkPill(c, run)}</td>
<td>${c.screenshot ? (() => { const s = shots.find((x) => x.shotNo === c.screenshot); return s ? `<details class="evidence"><summary>Screenshot ${c.screenshot}</summary>
<img loading="lazy" src="/runs/${run.id}/shots/${s.shot}" alt="Screenshot ${c.screenshot}"><a href="/runs/${run.id}/shots/${s.shot}" target="_blank">Open bigger</a></details>` : ""; })() : ""}</td></tr>`).join("")}
</table></div></div>` : ""}
${run.status === "needs_review" || run.review ? `<div class="card"><h2>Review</h2>${run.review
    ? `<p style="margin:0">${pill(run.status)} by ${esc(run.review.by)} ${ago(run.review.at)}${run.review.note ? `: ${esc(run.review.note)}` : ""}</p>`
    : `<form method="post" action="/runs/${run.id}/review" style="display:grid;gap:10px"><label>Note (optional)<input name="note" placeholder="What you checked"></label>
<div class="row"><button class="ok" name="decision" value="approve">Approve</button><button class="bad" name="decision" value="reject">Reject</button></div></form>`}</div>` : ""}
<div class="card"><div class="row" style="margin-bottom:10px"><h2 style="margin:0">Trace</h2>
<div class="filters" style="margin-left:auto">${["thinking", "web", "sql", "print", "env"].map((k) => `<label><input type="checkbox" checked onchange="document.querySelectorAll('.ev.${k}').forEach(e=>e.hidden=!this.checked)"> ${k === "env" ? "environments" : k}</label>`).join("")}</div></div>
<div class="timeline">${run.events.map(ev).join("")}</div></div>
<p class="muted" style="font-size:13px">Environments used: ${run.environments.map((e) => `${esc(e.id)} (${esc(e.customer)} ${esc(e.build)}${e.deleted ? ", deleted" : ""})`).join(", ") || "none"}.
Tokens: ${run.usage.input.toLocaleString()} in, ${run.usage.output.toLocaleString()} out, ${run.usage.cacheRead.toLocaleString()} from cache.</p>`, { refresh: live ? 4 : 0 });
}

export function loginPage(error) {
  return `<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Sign in · Ticket Runner</title><style>${CSS}</style></head><body>
<main style="max-width:380px;margin-top:12vh"><form class="card" method="post" action="/login" style="display:grid;gap:12px">
<h1 style="font-size:20px">Ticket Runner</h1>
<label>Password<input type="password" name="password" autocomplete="current-password" autofocus required></label>
${error ? `<p style="color:var(--bad);margin:0">${esc(error)}</p>` : ""}
<button class="primary">Sign in</button></form></main></body></html>`;
}
