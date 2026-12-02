#!/usr/bin/env bash
# Run the "done means" checks against the Azure orchestrator, as caller claude. Results: out/timings.json.
#   infra/timing.sh [timing.py options, e.g. --runs 5 --skip-golden]
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_subscription
MCP_URL="https://$(main_output envhostFqdn)/mcp"
MCP_KEY="$(az keyvault secret show --vault-name "$(base_output keyVaultName)" -n api-key-claude --query value -o tsv)"
export MCP_URL MCP_KEY
exec "$ROOT/scripts/timing.py" --out "$ROOT/out/timings.json" "$@"
