#!/usr/bin/env bash
# Get or renew the Let's Encrypt certificate for the host name, proving the domain with a Route 53 TXT
# record (no port opened on the host), and store it as a PFX in Secrets Manager (envorch/pfx) for the host to load.
#   infra/aws/cert.sh            (renews only when under 30 days are left)
set -euo pipefail
. "$(dirname "$0")/lib.sh"
require_account
host="$(tf_out host_name)"
state="$HOME/.local/share/envorch-certbot"
mkdir -p "$state" && chmod 700 "$state"

if ! command -v certbot >/dev/null; then
  pipx install certbot==5.9.0 >/dev/null
  pipx inject certbot certbot-dns-route53==5.9.0 >/dev/null
fi

certbot certonly --dns-route53 -d "$host" --non-interactive --agree-tos --register-unsafely-without-email \
  --keep-until-expiring --config-dir "$state/config" --work-dir "$state/work" --logs-dir "$state/logs" -q

live="$state/config/live/$host"
pfx="$(mktemp --suffix .pfx)"; chmod 600 "$pfx"
trap 'rm -f "$pfx"' EXIT
PFX_PASSWORD="$(aws secretsmanager get-secret-value --secret-id "$(tf_out config_secret)" --query SecretString --output text \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["pfx_password"])')" \
  openssl pkcs12 -export -in "$live/fullchain.pem" -inkey "$live/privkey.pem" -out "$pfx" -passout env:PFX_PASSWORD
aws secretsmanager put-secret-value --secret-id "$(tf_out pfx_secret)" --secret-binary "fileb://$pfx" --output text --query VersionId >/dev/null
echo "certificate for $host stored in $(tf_out pfx_secret), valid until $(openssl x509 -enddate -noout -in "$live/cert.pem" | cut -d= -f2)"
