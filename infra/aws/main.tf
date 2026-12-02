# Environment Orchestrator prototype on AWS (us-east-1). Your own values come from settings.sh.
# One Windows host with SQL Server 2019 Developer; customer databases live in S3 as detached files and are cached on
# the host's local NVMe drive (ReFS) for block cloning. Throwaway: `infra/aws/down.sh` removes all of it.

terraform {
  required_version = ">= 1.11"
  required_providers {
    aws    = { source = "hashicorp/aws", version = "~> 6.0" }
    random = { source = "hashicorp/random", version = "~> 3.6" }
  }
  # Bucket and key come from settings.sh through tf_init in lib.sh.
  backend "s3" {
    region       = "us-east-1"
    encrypt      = true
    use_lockfile = true
  }
}

provider "aws" {
  region = "us-east-1"
  default_tags {
    tags = { project = "envorch-prototype", repo = "brewhaha-qa", isolation = "isolated" }
  }
}

variable "allowed_cidrs" {
  description = "Public IPs allowed in on 443 (MCP) and 9000-9100 (environments)."
  type        = list(string)
}

variable "instance_type" {
  description = "Needs local NVMe instance storage (the 'd' in m6id) for the ReFS cache."
  type        = string
  default     = "m6id.xlarge"
}

variable "host_name" {
  description = "Full DNS name of the host, inside dns_zone."
  type        = string
}

variable "dns_zone" {
  description = "An existing Route 53 public zone, like example.com."
  type        = string
}

variable "api_key_owners" {
  description = "One API key per caller. Must include ticket-runner, which the web app uses."
  type        = list(string)
}

data "aws_caller_identity" "me" {}

data "aws_route53_zone" "zone" {
  name = "${var.dns_zone}."
}

data "aws_ami" "windows" {
  most_recent = true
  owners      = ["amazon"]
  filter {
    name   = "name"
    values = ["Windows_Server-2022-English-Full-Base-*"]
  }
}

data "aws_availability_zones" "up" {
  state = "available"
}

# --- Network: its own VPC, one public subnet, nothing peered or shared. ---

resource "aws_vpc" "envorch" {
  cidr_block           = "10.50.0.0/16"
  enable_dns_hostnames = true
  tags                 = { Name = "envorch" }
}

resource "aws_internet_gateway" "envorch" {
  vpc_id = aws_vpc.envorch.id
}

resource "aws_subnet" "public" {
  vpc_id            = aws_vpc.envorch.id
  cidr_block        = "10.50.1.0/24"
  availability_zone = data.aws_availability_zones.up.names[0]
  tags              = { Name = "envorch-public" }
}

resource "aws_route_table" "public" {
  vpc_id = aws_vpc.envorch.id
  route {
    cidr_block = "0.0.0.0/0"
    gateway_id = aws_internet_gateway.envorch.id
  }
}

resource "aws_route_table_association" "public" {
  subnet_id      = aws_subnet.public.id
  route_table_id = aws_route_table.public.id
}

resource "aws_security_group" "host" {
  name        = "envorch-host"
  description = "MCP and environments from the allowed IPs only; admin access is through SSM"
  vpc_id      = aws_vpc.envorch.id

  ingress {
    description = "MCP over HTTPS"
    from_port   = 443
    to_port     = 443
    protocol    = "tcp"
    cidr_blocks = var.allowed_cidrs
  }
  ingress {
    description = "Ticket Runner web app"
    from_port   = 8443
    to_port     = 8443
    protocol    = "tcp"
    cidr_blocks = var.allowed_cidrs
  }
  ingress {
    description = "Environments (Brewhaha)"
    from_port   = 9000
    to_port     = 9100
    protocol    = "tcp"
    cidr_blocks = var.allowed_cidrs
  }
  egress {
    from_port   = 0
    to_port     = 0
    protocol    = "-1"
    cidr_blocks = ["0.0.0.0/0"]
  }
}

# --- S3: golden database files, published builds, Run Command output. ---

resource "aws_s3_bucket" "golden" {
  bucket        = "envorch-golden-${data.aws_caller_identity.me.account_id}"
  force_destroy = true
}

resource "aws_s3_bucket_public_access_block" "golden" {
  bucket                  = aws_s3_bucket.golden.id
  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

resource "aws_s3_bucket_server_side_encryption_configuration" "golden" {
  bucket = aws_s3_bucket.golden.id
  rule {
    apply_server_side_encryption_by_default { sse_algorithm = "AES256" }
  }
}

resource "aws_s3_bucket_lifecycle_configuration" "golden" {
  bucket = aws_s3_bucket.golden.id
  rule {
    id     = "expire-run-command-output"
    status = "Enabled"
    filter { prefix = "ssm-output/" }
    expiration { days = 7 }
  }
}

# --- Secrets: generated here, read by the host through its role. ---

resource "random_password" "sql_admin" {
  length           = 32
  special          = true
  override_special = "!#%*-_=+"
}

resource "random_password" "pfx" {
  length  = 32
  special = false
}

# Password for the Ticket Runner web app: var.runner_password (set in the uncommitted terraform.tfvars), else random.
variable "runner_password" {
  type      = string
  default   = ""
  sensitive = true
}

resource "random_password" "runner_ui" {
  length  = 16
  special = false
}

resource "random_password" "api_key" {
  for_each = toset(var.api_key_owners)
  length   = 48
  special  = false
}

resource "aws_secretsmanager_secret" "config" {
  name                    = "envorch/config"
  recovery_window_in_days = 0
}

resource "aws_secretsmanager_secret_version" "config" {
  secret_id = aws_secretsmanager_secret.config.id
  secret_string = jsonencode({
    sql_admin_password = random_password.sql_admin.result
    pfx_password       = random_password.pfx.result
    runner_password    = var.runner_password != "" ? var.runner_password : random_password.runner_ui.result
    api_keys           = { for owner, p in random_password.api_key : p.result => owner }
  })
}

# The HTTPS certificate (PFX), issued through Route 53 DNS and uploaded by infra/aws/cert.sh.
resource "aws_secretsmanager_secret" "pfx" {
  name                    = "envorch/pfx"
  recovery_window_in_days = 0
}

# The Anthropic API key for the Ticket Runner: put in Secrets Manager by hand, not managed here (its value never enters state).
data "aws_secretsmanager_secret" "anthropic" {
  name = "envorch/anthropic"
}

# --- The host's role: SSM, its bucket, its secrets. ---

resource "aws_iam_role" "host" {
  name = "envorch-host"
  assume_role_policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Principal = { Service = "ec2.amazonaws.com" }, Action = "sts:AssumeRole" }]
  })
}

resource "aws_iam_role_policy_attachment" "ssm" {
  role       = aws_iam_role.host.name
  policy_arn = "arn:aws:iam::aws:policy/AmazonSSMManagedInstanceCore"
}

resource "aws_iam_role_policy" "host" {
  name = "envorch-host"
  role = aws_iam_role.host.id
  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect   = "Allow"
        Action   = ["s3:ListBucket", "s3:GetBucketLocation"]
        Resource = aws_s3_bucket.golden.arn
      },
      {
        Effect   = "Allow"
        Action   = ["s3:GetObject", "s3:PutObject", "s3:DeleteObject", "s3:AbortMultipartUpload"]
        Resource = "${aws_s3_bucket.golden.arn}/*"
      },
      {
        Effect   = "Allow"
        Action   = ["secretsmanager:GetSecretValue"]
        Resource = [aws_secretsmanager_secret.config.arn, aws_secretsmanager_secret.pfx.arn, data.aws_secretsmanager_secret.anthropic.arn]
      },
    ]
  })
}

resource "aws_iam_instance_profile" "host" {
  name = "envorch-host"
  role = aws_iam_role.host.name
}

# --- The host. ---

resource "aws_instance" "host" {
  ami                         = data.aws_ami.windows.id
  instance_type               = var.instance_type
  subnet_id                   = aws_subnet.public.id
  vpc_security_group_ids      = [aws_security_group.host.id]
  iam_instance_profile        = aws_iam_instance_profile.host.name
  associate_public_ip_address = true

  root_block_device {
    volume_type = "gp3"
    volume_size = 100
    encrypted   = true
  }

  metadata_options {
    http_tokens = "required"
  }

  lifecycle {
    ignore_changes = [ami]
  }

  tags = { Name = "envorch-host" }
}

resource "aws_eip" "host" {
  instance = aws_instance.host.id
  domain   = "vpc"
  tags     = { Name = "envorch-host" }
}

resource "aws_route53_record" "host" {
  zone_id = data.aws_route53_zone.zone.zone_id
  name    = var.host_name
  type    = "A"
  ttl     = 300
  records = [aws_eip.host.public_ip]
}

# --- Nightly stop at 7 PM Central. ---

resource "aws_iam_role" "scheduler" {
  name = "envorch-scheduler"
  assume_role_policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Principal = { Service = "scheduler.amazonaws.com" }, Action = "sts:AssumeRole" }]
  })
}

resource "aws_iam_role_policy" "scheduler" {
  name = "stop-envorch-host"
  role = aws_iam_role.scheduler.id
  policy = jsonencode({
    Version   = "2012-10-17"
    Statement = [{ Effect = "Allow", Action = "ec2:StopInstances", Resource = aws_instance.host.arn }]
  })
}

resource "aws_scheduler_schedule" "nightly_stop" {
  name                         = "envorch-nightly-stop"
  schedule_expression          = "cron(0 19 * * ? *)"
  schedule_expression_timezone = "America/Chicago"
  flexible_time_window { mode = "OFF" }
  target {
    arn      = "arn:aws:scheduler:::aws-sdk:ec2:stopInstances"
    role_arn = aws_iam_role.scheduler.arn
    input    = jsonencode({ InstanceIds = [aws_instance.host.id] })
  }
}

output "instance_id" { value = aws_instance.host.id }
output "host_name" { value = var.host_name }
output "public_ip" { value = aws_eip.host.public_ip }
output "bucket" { value = aws_s3_bucket.golden.bucket }
output "config_secret" { value = aws_secretsmanager_secret.config.name }
output "pfx_secret" { value = aws_secretsmanager_secret.pfx.name }
