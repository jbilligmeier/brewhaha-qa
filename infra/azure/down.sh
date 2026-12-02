#!/usr/bin/env bash
# Delete everything: the whole resource group (VMs, disks, network, vault, storage). Not reversible.
#   infra/down.sh            asks first
#   infra/down.sh --yes      no question
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_subscription
if [ "${1:-}" != "--yes" ]; then
  read -r -p "Delete resource group $RG and everything in it? Type the name to confirm: " answer
  [ "$answer" = "$RG" ] || { echo "Not deleted."; exit 1; }
fi
kv="$(base_output keyVaultName 2>/dev/null || true)"
az group delete -n "$RG" --yes
# The vault is soft-deleted for 7 days; purge it so a rerun of up.sh can reuse the name.
[ -n "$kv" ] && az keyvault purge -n "$kv" -l "$LOCATION" -o none 2>/dev/null || true
echo "Deleted $RG."
