# Environment Orchestrator on AWS: prototype plan

Written 2026-11-23. Replaces the Azure proof of concept (deleted the same day; results in `results.md`).

## What we're proving

Customer databases live in S3 as cleanly detached, uncompressed files. The host downloads a customer's files the
first time they're needed, keeps them in a ReFS cache, and gives every environment a block clone of them. Measure
both: a **cold** create (download + clone) and a **warm** one (clone only), including a 10 GB customer.

## Shape

- **AWS**: one account, `us-east-1`. Terraform in this repo (`infra/aws/`), state in an existing bucket under its
  own key. Nothing shared with other stacks except the DNS zone.
- **One Windows host** (`m7i.xlarge`: 4 vCPU, 16 GB), Windows Server 2022. AWS has no SQL Server Developer
  image, so setup installs **SQL Server 2019 Developer** (free; attached database files work on the same
  SQL Server version or newer).
- **Disks**: system volume, plus a gp3 volume formatted **ReFS** for the cache and the environments' clones, with
  throughput raised to 500 MB/s for fast downloads. Snapshots for reset on an NTFS folder on the system volume.
- **S3 bucket** for the golden files: `<customer>/<build>/` with `.mdf`/`.ldf` and a manifest. Private, encrypted.
- **No second server**: sim-source's job (seeding, publishing) runs once on the host and lands in S3.
- **Access**: security group open only to the tester's IP on 443 and 9000–9100. Setup and fixes go through SSM (no RDP,
  no open admin ports). Secrets in Secrets Manager.
- **HTTPS**: `envorch.example.com` on an Elastic IP; Let's Encrypt certificate checked through Route 53 DNS, so port
  80 is never opened.
- **Nightly stop** at 7 PM Central (EventBridge Scheduler), like Azure.

## Code changes

- **Publish job** (replaces the golden refresh): seed each customer, run FakeUpdater for each newer build, detach
  cleanly, upload files + manifest to S3. Adds one large customer at 10 GB for the S3 timing.
- **Orchestrator**: a cache in front of S3. On create: if the customer's files at that build are missing or their
  S3 version changed, download them in parallel to the ReFS cache, then clone and attach as before. `prefetch` tool
  warms the cache ahead of time. Returns whether the create was cold or warm, with step timings.
- **Removed**: backup/restore, plain attach, the baseline path and sim-source. Brewhaha, the updater, the tax
  bug, logins, reset, the MCP tools and the demo prompts stay.

## Cost

- Running: about $0.40/hour (Windows instance; SQL Developer is free).
- Stopped: about $1.20/day (disks, Elastic IP, S3 ~20 GB).
- The account's budget alert is $50/month for everything in it. A month of evenings-only use plus idle costs comes
  to roughly $40–50, so `down` (destroy everything but S3) when it won't be used for a week; `up` brings it back
  in about 25 minutes.

## Done means

- Warm create under 10 s; cold create of a 1.6 GB and a 10 GB customer, timed step by step.
- Reset, delete, three at once, isolation and the version mismatch still pass; the tax-bug demo still works.
- One `up` and one `down` command; results in `docs/results.md`.
