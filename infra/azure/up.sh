#!/usr/bin/env bash
# Create (or update) the whole proof of concept in one Azure resource group (see lib.sh).
#   infra/up.sh [--allow-ip <ip>]... [--size-gb 1.5] [--reseed]
# Safe to rerun: secrets are created once, deployments and VM setup are idempotent, seeding runs only once unless
# --reseed. Secrets are generated straight into the Key Vault and never printed.
set -euo pipefail
. "$(dirname "$0")/lib.sh"

allowed=()
size_gb=1.5
reseed=false
while [ $# -gt 0 ]; do
  case "$1" in
    --allow-ip) allowed+=("$2"); shift 2 ;;
    --size-gb) size_gb="$2"; shift 2 ;;
    --reseed) reseed=true; shift ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
done
[ ${#allowed[@]} -eq 0 ] && allowed=("$(curl -s https://api.ipify.org)")
allowed_json="$(printf '%s\n' "${allowed[@]}" | python3 -c 'import json,sys;print(json.dumps([l.strip() if "/" in l else l.strip()+"/32" for l in sys.stdin if l.strip()]))')"
step() { echo "[$(date +%H:%M:%S)] $*"; }

require_subscription
step "resource group $RG in $LOCATION"
az group create -n "$RG" -l "$LOCATION" --tags project=envorch-poc isolation=isolated -o none

# Who is deploying: the signed-in principal's object id, from its own token.
oid="$(az account get-access-token --query accessToken -o tsv | python3 -c '
import base64, json, sys
p = sys.stdin.read().split(".")[1]; p += "=" * (-len(p) % 4)
print(json.loads(base64.urlsafe_b64decode(p))["oid"])')"
ptype="$(az account show --query user.type -o tsv)"
[ "$ptype" = "servicePrincipal" ] && ptype=ServicePrincipal || ptype=User

step "stage 1: key vault and artifact storage"
az deployment group create -g "$RG" -n base -f "$INFRA/base.bicep" \
  -p deployerObjectId="$oid" deployerPrincipalType="$ptype" -o none
kv="$(base_output keyVaultName)"; kv_id="$(base_output keyVaultId)"; st="$(base_output storageAccountName)"

step "secrets (created once, never printed)"
secret_tmp="$(mktemp)"; chmod 600 "$secret_tmp"
trap 'rm -f "$secret_tmp"' EXIT
make_secret() {
  local name="$1" value="$2"
  if az keyvault secret show --vault-name "$kv" -n "$name" --query id -o tsv >/dev/null 2>&1; then return; fi
  printf '%s' "$value" > "$secret_tmp"
  for i in $(seq 1 20); do   # the role assignment can take a minute to apply
    az keyvault secret set --vault-name "$kv" -n "$name" --file "$secret_tmp" -o none 2>/dev/null && break
    sleep 15
  done
  : > "$secret_tmp"
  az keyvault secret show --vault-name "$kv" -n "$name" --query id -o tsv >/dev/null
}
make_secret vm-admin-password "Vm1!$(openssl rand -hex 16)"
make_secret sql-admin-password "Sq1!$(openssl rand -hex 16)"
make_secret envorch-password "Eo1!$(openssl rand -hex 16)"
make_secret pfx-password "$(openssl rand -hex 24)"
make_secret api-key-tester "$(openssl rand -hex 24)"
make_secret api-key-claude "$(openssl rand -hex 24)"

step "publish for Windows and upload"
"$ROOT/scripts/publish.sh" win-x64
art="$ROOT/out/artifacts"; rm -rf "$art"; mkdir -p "$art"
zipdir() { python3 -c 'import shutil,sys; shutil.make_archive(sys.argv[1], "zip", sys.argv[2])' "${2%.zip}" "$1"; }
zipdir "$ROOT/out/win-x64/builds" "$art/builds.zip"
zipdir "$ROOT/out/win-x64/orchestrator" "$art/orchestrator.zip"
zipdir "$ROOT/out/win-x64/seeder" "$art/seeder.zip"
# win-acme 2.2.9.1701 (May 2024), pinned and checked.
wacs="$ROOT/out/win-acme.zip"
if [ ! -f "$wacs" ]; then
  curl -sSL -o "$wacs" https://github.com/win-acme/win-acme/releases/download/v2.2.9.1701/win-acme.v2.2.9.1701.x64.pluggable.zip
fi
cp "$wacs" "$art/win-acme.zip"
for f in "$art"/*.zip; do
  for i in $(seq 1 20); do
    az storage blob upload --auth-mode login --account-name "$st" -c artifacts -n "$(basename "$f")" -f "$f" --overwrite -o none 2>/dev/null && break
    sleep 15
  done
done

step "stage 2: network, VMs, SQL registration, auto-shutdown (allowed in: $allowed_json)"
params="$(mktemp --suffix .json)"
cat > "$params" <<EOF
{
  "\$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
  "contentVersion": "1.0.0.0",
  "parameters": {
    "keyVaultName": { "value": "$kv" },
    "storageAccountName": { "value": "$st" },
    "allowedIps": { "value": $allowed_json },
    "adminPassword": { "reference": { "keyVault": { "id": "$kv_id" }, "secretName": "vm-admin-password" } },
    "sqlAdminPassword": { "reference": { "keyVault": { "id": "$kv_id" }, "secretName": "sql-admin-password" } }
  }
}
EOF
az deployment group create -g "$RG" -n main -f "$INFRA/main.bicep" -p @"$params" -o none
rm -f "$params"
fqdn="$(main_output envhostFqdn)"

step "VM setup (sim-source seeds the customers; this is the long part)"
run_vm sim-source source-setup.ps1 "Vault=$kv" "Account=$st" "SizeGb=$size_gb" "Reseed=$reseed" > "$ROOT/out/source-setup.log" 2>&1 &
src_pid=$!
run_vm sim-envhost envhost-setup.ps1 "Vault=$kv" "Account=$st" "Fqdn=$fqdn"

step "certificate (port 80 open to the internet only for this step)"
"$INFRA/cert.sh"

step "waiting for sim-source seeding to finish"
if ! wait $src_pid; then cat "$ROOT/out/source-setup.log"; exit 1; fi
tail -12 "$ROOT/out/source-setup.log"

step "checking https://$fqdn/healthz"
for i in $(seq 1 30); do curl -sf "https://$fqdn/healthz" >/dev/null && break; sleep 5; done
curl -sf "https://$fqdn/healthz" && echo
step "done: MCP at https://$fqdn/mcp (keys: api-key-tester / api-key-claude in $kv)"
