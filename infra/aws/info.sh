#!/usr/bin/env bash
# Where things are. Prints no secrets.
#   infra/aws/info.sh            the MCP URL, host state, and the command that prints your key
#   eval "$(infra/aws/info.sh --env)"   sets MCP_URL and MCP_KEY (Claude's key) for scripts/mcp.sh and friends
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_account
key_for() {
  aws secretsmanager get-secret-value --secret-id "$(tf_out config_secret)" --query SecretString --output text |
    python3 -c 'import json,sys; o=sys.argv[1]; print(next(k for k,v in json.load(sys.stdin)["api_keys"].items() if v==o))' "$1"
}
if [ "${1:-}" = "--env" ]; then
  echo "export MCP_URL=https://$(tf_out host_name)/mcp MCP_KEY=$(key_for "$CLAUDE_KEY_OWNER")"
  exit 0
fi
echo "MCP URL:  https://$(tf_out host_name)/mcp"
echo "Host:     $(aws ec2 describe-instances --instance-ids "$(tf_out instance_id)" --query 'Reservations[0].Instances[0].State.Name' --output text)"
echo "S3:       s3://$(tf_out bucket)/golden/"
echo "Your key: aws secretsmanager get-secret-value --secret-id envorch/config --query SecretString --output text | python3 -c 'import json,sys;print(next(k for k,v in json.load(sys.stdin)[\"api_keys\"].items() if v==\"$KEY_OWNER\"))'"
