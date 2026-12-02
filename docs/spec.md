# Environment Orchestrator: proof of concept spec

Written 2026-11-19.
Changes agreed while building are listed at the end.

## Goal

Prove that a tester's Claude can ask an MCP server for a test environment and get a working URL in under 5 minutes,
then stage data and reset it through the same MCP server.

## Hard rule: total isolation

- Everything lives in one new Azure resource group with its own virtual network.
- No connection of any kind to any company's or customer's network, file servers or SQL servers, or real builds, data
  or license keys.
- Brewhaha, its schema and its data are all made up (see Brewhaha).

## What is being simulated

| Part | What it is |
| --- | --- |
| sim-files share | `Builds\<version>\` and `Test Systems\Support\<customer>\`, `...\Implementation\<customer>\` |
| sim-source-sql | SQL Server holding the fake customers' databases |
| sim-envhost | SQL Server plus the folders environments run from |
| Brewhaha | A small .NET web app: the fake ERP |
| FakeUpdater | A console app that upgrades a database set |
| Tester | A tester with Claude in Chrome and the MCP server connected |

Two VMs are enough: sim-source (file share + source SQL) and sim-envhost (SQL + orchestrator + environments).
Keeping them separate means the baseline pays for moving backups between servers.

## Brewhaha (ASP.NET Core, self-contained publish)

A published folder is a "build". Publish two versions: 3.14.0 and 3.14.1.

- Reads brewhaha.ini from the working directory first, then from beside the exe. Keys: SERVER, DATABASE (system
  database), PORT.
- On start, reads the system database:
  - companies: one row per company, with company database and docs database names.
  - sysinfo.buildnum: refuses to start if it doesn't match the app's version (a version check).
- Pages:
  - `/`: "Hello from", build version, SQL server, company list.
  - `/parts`: lists rows from the company database's parts table, with an add form. This is what a test drives in
    the browser.
  - `/health`: 200 when the database connection works.
- 3.14.1 shows one visible difference from 3.14.0 (a "fixed" label on /parts), so a negative-then-positive
  test is possible.

## FakeUpdater (console)

`FakeUpdater --ini <path> --to 3.14.1`: adds a column to parts and sets buildnum. No artificial delays anywhere:
it runs as fast as the work allows. It never downgrades.

## Fake data

A seed script creates N customers (default 6: 3 Support, 3 Implementation) on sim-source-sql, each with:

- `<Name>System` (tiny), `<Name>` company database, `<Name>Docs`.
- The company database is padded with filler rows to a configurable size (default 1.5 GB), so copy and restore times
  are realistic.
- A test system folder on the share containing the 3.14.0 build and a brewhaha.ini pointing at sim-source-sql.
- Customers differ in a few parts rows and settings, so a test can tell them apart.

## Orchestrator (service on sim-envhost)

Exposes an MCP server over streamable HTTP, protected by an API key.

| Tool | Does |
| --- | --- |
| list_customers | Lists test system folders on the share with their version |
| create_environment(customer, build) | Returns {id, url, build, databases, seconds_taken} |
| list_environments | Running environments with age and owner |
| run_sql(id, sql) | Runs SQL against that environment's databases only |
| reset_environment(id) | Rolls the databases back to the state at creation |
| delete_environment(id) | Stops the app, drops the databases, removes the folder, frees the port |

create_environment steps: find the golden database set for (customer, build) → restore it under new names → write
brewhaha.ini in a per-environment working folder → update companies → take database snapshots → start Brewhaha from
the build cache on a free port → wait for /health → return the URL.

Rules:

- run_sql must be unable to touch another environment's databases or sim-source-sql (a SQL login per environment).
- Environments expire after a time limit (default 8 hours).
- Every tool call is logged with caller, arguments and duration.

## Two paths to build and time

- Baseline (copy from source): back up on sim-source-sql, copy the files across to sim-envhost, restore, copy the test system
  folder, run FakeUpdater. This is the number to beat.
- Fast path:
  - A nightly job (run on demand in the proof of concept) syncs compressed backups of every customer into a golden
    store on sim-envhost.
  - The same job restores each one, runs FakeUpdater, and stores a second golden set at the newer build.
  - Builds are cached once on sim-envhost; environments run from the cache with only the ini in their own folder.
  - Request time is then: restore from local disk, write ini, start, health check.

## Azure

- Bicep (or az scripts) in the repo creates everything; one script tears it all down.
- SQL Server Developer edition images (free for dev/test; supports snapshots).
- Network security group allows inbound only from the tester's IP: the MCP port and the environment port range
  (9000–9100).
- The MCP endpoint is HTTPS with a publicly trusted certificate (Let's Encrypt on the VM's Azure DNS name), so
  Claude Code and the desktop app connect without any certificate setup. No self-signed certificates.
- VMs auto-shutdown nightly to limit cost.

## Done means

- [x] create_environment for a customer already in the golden store returns a working URL in under 5 minutes
      (target 3), measured over 5 runs, with per-step timings.
- [x] The baseline path is timed on the same customer, for comparison.
- [x] Negative then positive: one environment on 3.14.0 and one on 3.14.1 for the same customer, both from
      golden sets, neither waiting on FakeUpdater.
- [x] Three environments run at once without interfering.
- [x] From Claude: create an environment, add a part with run_sql, see it at /parts in Claude in Chrome, reset, see
      it gone.
- [x] A version mismatch (3.14.0 build on 3.14.1 databases) fails with a clear error.
- [x] A short results write-up with the timing table.

## Not in this proof of concept

Real data, containers, a warm pool, a web UI, multiple hosts, Entra sign-in.

## Later phases

- Per-environment SQL Server in a Linux container.
- Brewhaha in a Linux container (stands in for the next major version).

## Changes agreed while building

- Azure: one resource group in one subscription, East US 2.
- .NET 10 instead of .NET 8 (.NET 8 went out of support on 2026-11-10).
- VM size: the subscription is a Free Trial (4 vCPUs total), so two 2-vCPU / 8 GB VMs (Standard_D2s_v7; only v7
  sizes had capacity) instead of 4 vCPU / 16 GB.
- Let's Encrypt: port 80 opens to the internet only while the certificate is issued, then closes.
- One API key per caller, mapped to an owner name.
- Extra tool `refresh_golden_store` runs the nightly job on demand. `create_environment` also takes `method`
  ("fast" or "baseline") and, for testing the version check, `app_build`.
