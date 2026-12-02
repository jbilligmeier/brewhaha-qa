// Tickets and runs, kept as JSON files under the data folder (on the host's system disk, so they survive a stop).
// Screenshots sit next to each run: <data>/runs/<runId>/shots/NN.png.
import fs from "node:fs";
import path from "node:path";
import { randomBytes } from "node:crypto";

export class Store {
  constructor(dataDir, seedFile) {
    this.dir = dataDir;
    fs.mkdirSync(path.join(dataDir, "runs"), { recursive: true });
    this.ticketsFile = path.join(dataDir, "tickets.json");
    if (!fs.existsSync(this.ticketsFile) && seedFile && fs.existsSync(seedFile)) fs.copyFileSync(seedFile, this.ticketsFile);
    if (!fs.existsSync(this.ticketsFile)) fs.writeFileSync(this.ticketsFile, "[]");
  }

  // --- tickets ---
  tickets() { return JSON.parse(fs.readFileSync(this.ticketsFile, "utf8")); }
  ticket(id) { return this.tickets().find((t) => t.id === id) ?? null; }
  saveTicket(t) {
    const all = this.tickets();
    const i = all.findIndex((x) => x.id === t.id);
    t.updated = new Date().toISOString();
    if (i >= 0) all[i] = t; else { t.created = t.updated; all.push(t); }
    this.#write(this.ticketsFile, all);
    return t;
  }
  nextTicketId() {
    const n = Math.max(100, ...this.tickets().map((t) => Number(t.id.split("-")[1]) || 0));
    return `QA-${n + 1}`;
  }

  // --- runs ---
  runDir(id) { return path.join(this.dir, "runs", id); }
  run(id) {
    const f = path.join(this.runDir(id), "run.json");
    return fs.existsSync(f) ? JSON.parse(fs.readFileSync(f, "utf8")) : null;
  }
  runs() {
    return fs.readdirSync(path.join(this.dir, "runs"))
      .map((id) => this.run(id)).filter(Boolean)
      .sort((a, b) => b.created.localeCompare(a.created));
  }
  newRun(ticket, trigger) {
    const id = `r${Date.now().toString(36)}${randomBytes(2).toString("hex")}`;
    fs.mkdirSync(path.join(this.runDir(id), "shots"), { recursive: true });
    const run = {
      id, ticketId: ticket.id, ticketTitle: ticket.title, trigger, status: "queued",
      created: new Date().toISOString(), ticket, events: [], verdict: null, review: null,
      usage: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, usd: 0 }, environments: [],
    };
    this.saveRun(run);
    return run;
  }
  saveRun(run) { this.#write(path.join(this.runDir(run.id), "run.json"), run); }

  #write(file, value) {
    const tmp = file + ".tmp";
    fs.writeFileSync(tmp, JSON.stringify(value, null, 1));
    fs.renameSync(tmp, file);
  }
}
