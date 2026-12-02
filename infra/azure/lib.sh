# Shared settings and helpers for the infra scripts. Source it; don't run it.
RG="${RG:-your-resource-group}"
LOCATION="${LOCATION:-eastus2}"
SUBSCRIPTION_NAME="${SUBSCRIPTION_NAME:-your-subscription}"
INFRA="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$INFRA/../.." && pwd)"
az() { "$HOME/.local/bin/az" "$@"; }

# Refuse to touch any subscription but the one named above.
require_subscription() {
  local current
  current="$(az account show --query name -o tsv)"
  if [ "$current" != "$SUBSCRIPTION_NAME" ]; then
    echo "Signed in to '$current', not '$SUBSCRIPTION_NAME'. Stopping." >&2
    exit 1
  fi
}

base_output() { az deployment group show -g "$RG" -n base --query "properties.outputs.$1.value" -o tsv; }
main_output() { az deployment group show -g "$RG" -n main --query "properties.outputs.$1.value" -o tsv; }

# run_vm <vm> <script under infra/vm> [Name=value ...]
# Sends common.ps1 plus the script through Run Command and prints what it wrote. Fails if the script threw.
run_vm() {
  local vm="$1" script="$2"; shift 2
  local tmp; tmp="$(mktemp --suffix .ps1)"
  # param() must come first, so common.ps1 goes right after it.
  awk -v common="$INFRA/vm/common.ps1" '
    !done && /^param\(/ { print; while ((getline line < common) > 0) print line; done=1; next }
    { print }' "$INFRA/vm/$script" > "$tmp"
  local out; out="$(mktemp --suffix .json)"
  az vm run-command invoke -g "$RG" -n "$vm" --command-id RunPowerShellScript --scripts @"$tmp" \
    ${1:+--parameters "$@"} -o json > "$out"
  rm -f "$tmp"
  python3 - "$vm" "$script" "$out" <<'EOF'
import json, sys
d = json.load(open(sys.argv[3]))
msgs = {v["code"].split("/")[1]: v.get("message", "") for v in d.get("value", [])}
print(msgs.get("StdOut", "").rstrip())
err = msgs.get("StdErr", "").strip()
if err:
    print(f"--- {sys.argv[1]} {sys.argv[2]} stderr:\n{err}", file=sys.stderr)
    sys.exit(1)
EOF
  local rc=$?
  rm -f "$out"
  return $rc
}
