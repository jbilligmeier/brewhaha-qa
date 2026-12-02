#!/usr/bin/env bash
# Start or stop (deallocate, so no compute charge) both VMs, or show their state.
#   infra/vms.sh start | stop | status
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_subscription
case "${1:-status}" in
  start)  az vm start -g "$RG" --ids $(az vm list -g "$RG" --query "[].id" -o tsv) -o none; echo started ;;
  stop)   az vm deallocate -g "$RG" --ids $(az vm list -g "$RG" --query "[].id" -o tsv) -o none; echo "deallocated (disks still cost about \$1.50/day)" ;;
  status) az vm list -g "$RG" -d --query "[].{vm:name, power:powerState}" -o table ;;
  *) echo "usage: infra/vms.sh start|stop|status" >&2; exit 2 ;;
esac
