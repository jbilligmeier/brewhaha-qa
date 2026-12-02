#!/usr/bin/env bash
# Call one MCP tool on the orchestrator and print its result (structured content if present, else the text).
#   scripts/mcp.sh <tool> ['<json arguments>']
# Reads MCP_URL and MCP_KEY from the environment, or from out/e2e/mcp.env.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
if [ -z "${MCP_URL:-}" ] && [ -f "$root/out/e2e/mcp.env" ]; then set -a; . "$root/out/e2e/mcp.env"; set +a; fi
tool="$1"; args="${2:-{\}}"
body=$(python3 -c 'import json,sys;print(json.dumps({"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":sys.argv[1],"arguments":json.loads(sys.argv[2])}}))' "$tool" "$args")
curl -sS --max-time 900 "$MCP_URL" -H "X-Api-Key: $MCP_KEY" -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" -d "$body" |
python3 -c '
import json,sys
raw=sys.stdin.read()
msgs=[l[5:].strip() for l in raw.splitlines() if l.startswith("data:")] or [raw]
for m in msgs:
    try: d=json.loads(m)
    except Exception: print(raw); sys.exit(1)
    if "error" in d: print("ERROR:", json.dumps(d["error"])); sys.exit(1)
    r=d.get("result",{})
    if r.get("isError"): print("TOOL ERROR:", " ".join(c.get("text","") for c in r.get("content",[]))); sys.exit(1)
    if "structuredContent" in r: print(json.dumps(r["structuredContent"],indent=1))
    else: print("\n".join(c.get("text","") for c in r.get("content",[])))
'
