#!/usr/bin/env bash
# Start, stop or show the host. Stopped, only its disk, IP and S3 cost anything (about $0.30/day). After a start the
# local NVMe cache is empty; the orchestrator refills it from S3 in the background.
#   infra/aws/vms.sh start | stop | status
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_account
id="$(tf_out instance_id)"
case "${1:-status}" in
  start)  aws ec2 start-instances --instance-ids "$id" >/dev/null; aws ec2 wait instance-running --instance-ids "$id"
          for i in $(seq 1 60); do curl -sf "https://$(tf_out host_name)/healthz" >/dev/null && break; sleep 5; done
          curl -sf "https://$(tf_out host_name)/healthz" >/dev/null && echo "running: https://$(tf_out host_name)/mcp" || echo "started, orchestrator not answering yet" ;;
  stop)   aws ec2 stop-instances --instance-ids "$id" >/dev/null; echo "stopping" ;;
  status) aws ec2 describe-instances --instance-ids "$id" --query "Reservations[0].Instances[0].State.Name" --output text ;;
  *) echo "usage: infra/aws/vms.sh start|stop|status" >&2; exit 2 ;;
esac
