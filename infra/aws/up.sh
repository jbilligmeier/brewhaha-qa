#!/usr/bin/env bash
# Create or update the AWS prototype: Terraform, then the host (SQL Server, orchestrator), the certificate, and the
# golden files in S3 (published once). Safe to rerun; a rerun ships the current code.
#   infra/aws/up.sh [--allow-ip <ip>]... [--republish] [--size-gb 1.5] [--big-gb 10]
set -euo pipefail
. "$(dirname "$0")/lib.sh"
export PATH="$HOME/.local/bin:$PATH"
allowed=(); republish=false; size_gb=1.5; big_gb=10
while [ $# -gt 0 ]; do
  case "$1" in
    --allow-ip) allowed+=("$2"); shift 2 ;;
    --republish) republish=true; shift ;;
    --size-gb) size_gb="$2"; shift 2 ;;
    --big-gb) big_gb="$2"; shift 2 ;;
    *) echo "unknown option $1" >&2; exit 2 ;;
  esac
done
[ ${#allowed[@]} -eq 0 ] && allowed=("$(curl -s https://api.ipify.org)")
cidrs="$(printf '%s\n' "${allowed[@]}" | python3 -c 'import json,sys;print(json.dumps([l.strip() if "/" in l else l.strip()+"/32" for l in sys.stdin if l.strip()]))')"
step() { echo "[$(date +%H:%M:%S)] $*"; }

require_account
step "terraform (allowed in: $cidrs)"
tf_init >/dev/null
terraform -chdir="$AWS_DIR" plan -input=false -var "allowed_cidrs=$cidrs" -out=tfplan | grep -E "^Plan:|No changes" || true
terraform -chdir="$AWS_DIR" apply -input=false tfplan | grep -E "^Apply complete" || true
rm -f "$AWS_DIR/tfplan"
bucket="$(tf_out bucket)"

step "publish for Windows and upload to S3"
"$ROOT/scripts/publish.sh" win-x64
art="$ROOT/out/artifacts"; rm -rf "$art"; mkdir -p "$art"
zipdir() { python3 -c 'import shutil,sys; shutil.make_archive(sys.argv[1], "zip", sys.argv[2])' "${2%.zip}" "$1"; }
zipdir "$ROOT/out/win-x64/builds" "$art/builds.zip"
zipdir "$ROOT/out/win-x64/orchestrator" "$art/orchestrator.zip"
zipdir "$ROOT/out/win-x64/seeder" "$art/seeder.zip"
cp "$AWS_DIR/host/boot.ps1" "$art/boot.ps1"
# The Ticket Runner ships as source plus its lockfile; the host installs its packages and browser.
python3 - "$ROOT/runner" "$art/runner.zip" <<'PY'
import os, sys, zipfile
src, out = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for top in ["src", "seed", "package.json", "package-lock.json"]:
        p = os.path.join(src, top)
        files = [p] if os.path.isfile(p) else [os.path.join(d, f) for d, _, fs in os.walk(p) for f in fs]
        for f in files: z.write(f, os.path.relpath(f, src))
PY
aws s3 cp --quiet --recursive "$art" "s3://$bucket/artifacts/"

step "waiting for the host"
aws ec2 start-instances --instance-ids "$(tf_out instance_id)" >/dev/null
wait_ssm
step "SQL Server 2019 Developer (about 15 minutes the first time)"
ssm_run install-sql.ps1

if ! aws secretsmanager get-secret-value --secret-id "$(tf_out pfx_secret)" --query VersionId --output text >/dev/null 2>&1; then
  step "certificate"
  "$AWS_DIR/cert.sh"
fi

step "orchestrator"
ssm_run setup.ps1 "Bucket=$bucket" "HostName=$(tf_out host_name)"

step "Ticket Runner"
ssm_run setup-runner.ps1 "Bucket=$bucket" "HostName=$(tf_out host_name)" "Reviewer=$KEY_OWNER"

if $republish || [ -z "$(aws s3 ls "s3://$bucket/golden/" 2>/dev/null)" ]; then
  step "seed and publish customers to S3 ($size_gb GB each, Grove $big_gb GB; about 20 minutes)"
  ssm_run publish.ps1 "Bucket=$bucket" "SizeGb=$size_gb" "BigGb=$big_gb"
fi

step "checking https://$(tf_out host_name)/healthz"
for i in $(seq 1 30); do curl -sf "https://$(tf_out host_name)/healthz" >/dev/null && break; sleep 5; done
curl -sf "https://$(tf_out host_name)/healthz" && echo
step "done: MCP at https://$(tf_out host_name)/mcp (infra/aws/info.sh shows how to get a key)"
