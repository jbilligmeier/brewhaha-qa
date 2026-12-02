#!/usr/bin/env bash
# Get (or keep) the Let's Encrypt certificate on sim-envhost and start the orchestrator with it.
# Port 80 is open to the internet only while this runs; the trap closes it on any exit.
#   infra/cert.sh
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_subscription
kv="$(base_output keyVaultName)"; st="$(base_output storageAccountName)"; fqdn="$(main_output envhostFqdn)"
close_80() {
  az network nsg rule delete -g "$RG" --nsg-name nsg-envorch -n temp-acme-http -o none 2>/dev/null || true
  echo "[$(date +%H:%M:%S)] port 80 closed"
}
trap close_80 EXIT
az network nsg rule create -g "$RG" --nsg-name nsg-envorch -n temp-acme-http --priority 200 --direction Inbound \
  --access Allow --protocol Tcp --source-address-prefixes Internet --destination-address-prefixes 10.40.1.20 \
  --destination-port-ranges 80 -o none
echo "[$(date +%H:%M:%S)] port 80 open for the certificate check"
run_vm sim-envhost envhost-cert.ps1 "Vault=$kv" "Account=$st" "Fqdn=$fqdn"
