# Shared helpers for the AWS scripts. Source it; don't run it.
AWS_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$AWS_DIR/../.." && pwd)"
[ -f "$AWS_DIR/settings.sh" ] || { echo "Copy infra/aws/settings.example.sh to infra/aws/settings.sh and fill it in." >&2; exit 1; }
. "$AWS_DIR/settings.sh"
export AWS_REGION=us-east-1 AWS_DEFAULT_REGION=us-east-1

require_account() {
  local acct; acct="$(aws sts get-caller-identity --query Account --output text)"
  [ "$acct" = "$ACCOUNT" ] || { echo "Signed in to AWS account $acct, not $ACCOUNT. Stopping." >&2; exit 1; }
}

tf_init() {
  terraform -chdir="$AWS_DIR" init -input=false "$@" \
    -backend-config="bucket=$TF_STATE_BUCKET" -backend-config="key=$TF_STATE_KEY"
}

tf_out() { terraform -chdir="$AWS_DIR" output -raw "$1"; }

# ssm_run <script under infra/aws/host> [NAME=value ...]
# Runs common.ps1 plus the script on the host through SSM Run Command, waits, prints its full output (kept in S3),
# and fails if the script failed. NAME=value pairs become $NAME variables at the top of the script.
ssm_run() {
  local script="$1"; shift
  local instance bucket tmp id st
  instance="$(tf_out instance_id)"; bucket="$(tf_out bucket)"
  tmp="$(mktemp --suffix .json)"
  python3 - "$AWS_DIR/host/common.ps1" "$AWS_DIR/host/$script" "$@" > "$tmp" <<'EOF'
import json, sys
common, script, *pairs = sys.argv[1:]
head = [f"${k} = '{v}'" for k, v in (p.split("=", 1) for p in pairs)]
lines = head + open(common).read().splitlines() + open(script).read().splitlines()
print(json.dumps({"commands": lines, "executionTimeout": ["7200"]}))
EOF
  id="$(aws ssm send-command --instance-ids "$instance" --document-name AWS-RunPowerShellScript \
    --parameters "file://$tmp" --timeout-seconds 600 --output-s3-bucket-name "$bucket" --output-s3-key-prefix ssm-output \
    --comment "$script" --query Command.CommandId --output text)"
  rm -f "$tmp"
  while :; do
    st="$(aws ssm get-command-invocation --command-id "$id" --instance-id "$instance" --query Status --output text 2>/dev/null || echo Pending)"
    case "$st" in Pending|InProgress|Delayed) sleep 10 ;; *) break ;; esac
  done
  aws s3 cp --quiet "s3://$bucket/ssm-output/$id/$instance/awsrunPowerShellScript/0.awsrunPowerShellScript/stdout" - 2>/dev/null || true
  if [ "$st" != "Success" ]; then
    echo "--- $script: $st" >&2
    aws s3 cp --quiet "s3://$bucket/ssm-output/$id/$instance/awsrunPowerShellScript/0.awsrunPowerShellScript/stderr" - >&2 2>/dev/null || true
    return 1
  fi
}

# wait_ssm: wait until the host has registered with SSM (after a start).
wait_ssm() {
  local instance; instance="$(tf_out instance_id)"
  for i in $(seq 1 60); do
    [ "$(aws ssm describe-instance-information --filters "Key=InstanceIds,Values=$instance" \
      --query 'InstanceInformationList[0].PingStatus' --output text 2>/dev/null)" = "Online" ] && return 0
    sleep 10
  done
  echo "host never came online in SSM" >&2; return 1
}
