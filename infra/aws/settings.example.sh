# Your own values for the AWS scripts. Copy to settings.sh (git-ignored) and fill in. No passwords or keys here.
# lib.sh sources it, so every script in this folder sees it, Terraform included (TF_VAR_*).
ACCOUNT="000000000000"                        # the only AWS account the scripts will touch
TF_STATE_BUCKET="your-terraform-state-bucket" # an existing S3 bucket for Terraform state
TF_STATE_KEY="brewhaha-qa/terraform.tfstate"
KEY_OWNER="tester"                            # whose API key info.sh points to, and the Ticket Runner's reviewer name
CLAUDE_KEY_OWNER="claude"                     # the API key info.sh --env uses

export TF_VAR_host_name="envorch.example.com"
export TF_VAR_dns_zone="example.com"          # an existing Route 53 public zone
export TF_VAR_api_key_owners='["tester", "claude", "ticket-runner"]'   # keep "ticket-runner"; the web app uses it
