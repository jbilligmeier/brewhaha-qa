#!/usr/bin/env bash
# Replace the IPs allowed in (MCP on 443, environments on 9000-9100). Default: this machine's public IP.
#   infra/allow-ip.sh [<ip> ...]
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_subscription
ips=("$@")
[ ${#ips[@]} -eq 0 ] && ips=("$(curl -s https://api.ipify.org)")
for rule in allow-mcp-https allow-environments; do
  az network nsg rule update -g "$RG" --nsg-name nsg-envorch -n "$rule" --source-address-prefixes "${ips[@]}" -o none
done
echo "allowed: ${ips[*]}"
