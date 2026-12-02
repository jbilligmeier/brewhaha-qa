# AGENTS.md: brewhaha-qa

Environment Orchestrator proof of concept: a tester's Claude asks an MCP server for a test environment (a private
copy of a fake customer's databases plus a running Brewhaha) and gets a URL in under 5 minutes, then stages data
and resets it through the same server. Spec and results: `docs/`.

## Hard rule: total isolation

- Everything lives in its own VPC in the one AWS account named in `infra/aws/settings.sh` (git-ignored; see
  `settings.example.sh`). Never create anything in another account.
- No connection of any kind to any company's or customer's network, file servers, SQL servers, or real builds, data or
  license keys. Brewhaha, its schema and its data are all made up.

## Layout

- `src/Sim.Common`: brewhaha.ini, build numbers, the fake schema, the upgrade logic.
- `src/Brewhaha`: the fake web app (`/`, `/parts`, `/health`). A published folder is a build; the build number is
  baked in at publish (`-p:AppBuild=3.14.1`).
- `src/FakeUpdater`: upgrades a database set; never downgrades.
- `src/Orchestrator`: the MCP server (streamable HTTP at `/mcp`, API key in `X-Api-Key`), the golden-store job and
  expiry. State lives in database `EnvOrch` on the host SQL.
- `seed/Seeder`: creates the fake customers on sim-source and their test system folders on the share.
- `infra/aws/`: Terraform and scripts. `scripts/`: publish, local end-to-end run, MCP caller.

## Working here

- .NET 10 SDK, user-local: `export PATH=$HOME/.dotnet:$PATH`.
- Unit tests: `dotnet test`. End to end without the cloud: `scripts/local-e2e.sh up`, then `scripts/mcp.sh <tool> '<json>'`,
  then `scripts/local-e2e.sh down`. It runs SQL Server and the orchestrator in Docker.
- AWS: scripts in `infra/aws/`. Secrets live in Secrets Manager; never print them. `infra/azure/` is the retired first version.
- The host stops at 7 PM Central. Stop it when not testing (`infra/aws/vms.sh stop`).
