#!/usr/bin/env bash
# Tear down the AWS prototype. Not reversible.
#   infra/aws/down.sh          the host and what only it needs (instance, disk, IP, DNS name, nightly stop); keeps the
#                              S3 golden files, secrets and network, so up.sh can bring it back (~25 minutes)
#   infra/aws/down.sh --all    everything, S3 files included
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_account
targets=(-target=aws_route53_record.host -target=aws_eip.host -target=aws_scheduler_schedule.nightly_stop
  -target=aws_iam_role_policy.scheduler -target=aws_instance.host)
what="the host (instance, disk, IP, DNS name, nightly stop); S3 files, secrets and network stay"
if [ "${1:-}" = "--all" ]; then targets=(); what="EVERYTHING, including the S3 golden files"; fi
read -r -p "Delete $what? Type 'delete' to confirm: " answer
[ "$answer" = "delete" ] || { echo "Nothing deleted."; exit 1; }
terraform -chdir="$AWS_DIR" destroy -input=false -auto-approve -var 'allowed_cidrs=["127.0.0.1/32"]' "${targets[@]}" | grep -E "Destroy complete|Error" || true
