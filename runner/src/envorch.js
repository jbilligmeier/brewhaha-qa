// A small client for the orchestrator's MCP server (JSON-RPC over streamable HTTP, stateless).
import https from "node:https";
import http from "node:http";

export class Envorch {
  constructor({ url, key, insecure = false }) {
    this.url = new URL(url);
    this.key = key;
    this.agent = this.url.protocol === "https:" ? new https.Agent({ rejectUnauthorized: !insecure, keepAlive: true }) : undefined;
    this.id = 1;
  }

  /** Call one MCP tool; returns its result object, or throws with the tool's error text. */
  async call(name, args = {}) {
    const body = JSON.stringify({ jsonrpc: "2.0", id: this.id++, method: "tools/call", params: { name, arguments: args } });
    const raw = await this.#post(body);
    const lines = raw.split("\n").filter((l) => l.startsWith("data:")).map((l) => l.slice(5).trim());
    const msg = JSON.parse(lines.length ? lines[lines.length - 1] : raw);
    if (msg.error) throw new Error(`${name}: ${msg.error.message ?? JSON.stringify(msg.error)}`);
    const result = msg.result;
    const text = (result.content ?? []).map((c) => c.text ?? "").join(" ");
    if (result.isError) throw new Error(text.replace(/^An error occurred invoking '[^']+': /, ""));
    let out = result.structuredContent ?? JSON.parse(text);
    if (out && typeof out === "object" && Object.keys(out).length === 1 && "result" in out) out = out.result;
    return out;
  }

  #post(body) {
    const lib = this.url.protocol === "https:" ? https : http;
    return new Promise((resolve, reject) => {
      const req = lib.request(this.url, {
        method: "POST", agent: this.agent, timeout: 900_000,
        headers: {
          "Content-Type": "application/json", Accept: "application/json, text/event-stream",
          "X-Api-Key": this.key, "Content-Length": Buffer.byteLength(body),
        },
      }, (res) => {
        let data = "";
        res.setEncoding("utf8");
        res.on("data", (c) => (data += c));
        res.on("end", () => (res.statusCode >= 400 ? reject(new Error(`MCP HTTP ${res.statusCode}: ${data.slice(0, 300)}`)) : resolve(data)));
      });
      req.on("timeout", () => req.destroy(new Error("MCP request timed out")));
      req.on("error", reject);
      req.end(body);
    });
  }
}
