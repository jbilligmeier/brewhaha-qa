#!/usr/bin/env bash
# Ship the current Ticket Runner to the host (without the rest of up.sh). Tickets and runs are kept.
#   infra/aws/deploy-runner.sh
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_account
zip="$(mktemp --suffix .zip)"
python3 - "$ROOT/runner" "$zip" <<'PY'
import os, sys, zipfile
src, out = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    for top in ["src", "seed", "package.json", "package-lock.json"]:
        p = os.path.join(src, top)
        files = [p] if os.path.isfile(p) else [os.path.join(d, f) for d, _, fs in os.walk(p) for f in fs]
        for f in files: z.write(f, os.path.relpath(f, src))
PY
aws s3 cp --quiet "$zip" "s3://$(tf_out bucket)/artifacts/runner.zip"; rm -f "$zip"
ssm_run setup-runner.ps1 "Bucket=$(tf_out bucket)" "HostName=$(tf_out host_name)" "Reviewer=$KEY_OWNER"
