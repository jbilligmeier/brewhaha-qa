#!/usr/bin/env bash
# Ship a new orchestrator (and builds) to the VMs without redoing the rest of up.sh.
#   infra/deploy-orchestrator.sh
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_subscription
kv="$(base_output keyVaultName)"; st="$(base_output storageAccountName)"; fqdn="$(main_output envhostFqdn)"
"$ROOT/scripts/publish.sh" win-x64
art="$ROOT/out/artifacts"; mkdir -p "$art"
python3 -c 'import shutil,sys; shutil.make_archive(sys.argv[1], "zip", sys.argv[2])' "$art/orchestrator" "$ROOT/out/win-x64/orchestrator"
az storage blob upload --auth-mode login --account-name "$st" -c artifacts -n orchestrator.zip -f "$art/orchestrator.zip" --overwrite -o none
run_vm sim-envhost envhost-setup.ps1 "Vault=$kv" "Account=$st" "Fqdn=$fqdn"
for i in $(seq 1 30); do curl -sf "https://$fqdn/healthz" >/dev/null && break; sleep 5; done
curl -sf "https://$fqdn/healthz" && echo
