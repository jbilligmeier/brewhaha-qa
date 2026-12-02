#!/usr/bin/env bash
# Where things are: the MCP URL, the VMs' state, and where the API keys live. Prints no secrets.
#   infra/info.sh
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_subscription
fqdn="$(main_output envhostFqdn)"
echo "MCP URL:   https://$fqdn/mcp"
echo "Keys:      Key Vault $(base_output keyVaultName), secrets api-key-tester and api-key-claude"
echo "           az keyvault secret show --vault-name $(base_output keyVaultName) -n api-key-tester --query value -o tsv"
echo "Allowed:   $(az network nsg rule show -g "$RG" --nsg-name nsg-envorch -n allow-mcp-https --query 'sourceAddressPrefixes' -o tsv | tr '\n' ' ')"
az vm list -g "$RG" -d --query "[].{vm:name, power:powerState, size:hardwareProfile.vmSize}" -o table
