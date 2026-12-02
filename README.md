# Environment Orchestrator proof of concept

A tester's Claude asks an MCP server for a test environment and gets a working URL in about 3 seconds, then stages
data and resets it through the same server. Everything is simulated (Brewhaha, fake customers). The live prototype
runs in AWS (`infra/aws/`, plan in [docs/aws-plan.md](docs/aws-plan.md)); the first one ran in Azure (`infra/azure/`,
deleted). Spec: [docs/spec.md](docs/spec.md). Results: [docs/results.md](docs/results.md).

![Ticket Runner: tickets and recent runs](docs/img/ticket-runner-home.png)

![A run: Claude's verdict, its checks and the evidence screenshot](docs/img/ticket-runner-run.png)

## Connect your Claude

You need the server address and your API key:

```bash
infra/aws/info.sh        # prints the MCP URL (https://envorch.example.com/mcp) and the command that prints your key
```

The firewall lets in only the allowed IPs (rerun `infra/aws/up.sh --allow-ip <ip>` to change them), so connect from
your own machine.

**Claude Code:**

```bash
claude mcp add --transport http envorch https://envorch.example.com/mcp --header "X-Api-Key: <key>"
```

**Claude desktop app:** don't use Settings → Connectors. Those connections come from Anthropic's servers, which
the firewall blocks, and they can't send an API-key header. Add this to `claude_desktop_config.json` instead; the
`mcp-remote` bridge runs on your machine (it needs Node.js):

```json
{
  "mcpServers": {
    "envorch": {
      "command": "npx",
      "args": ["-y", "mcp-remote@0.16.0", "https://envorch.example.com/mcp", "--header", "X-Api-Key:${ENVORCH_KEY}"],
      "env": { "ENVORCH_KEY": "<key>" }
    }
  }
}
```

Then ask Claude things like "list the customers", "make me an Acme environment on 3.14.1", "add a part TEST-1
to it", "reset it".

## Tools

| Tool | Does |
| --- | --- |
| `list_customers` | Customers' test system folders on the share, their build, and the builds ready in the golden store |
| `create_environment(customer, build, method?, app_build?)` | A private copy of the customer's databases plus a running Brewhaha; returns id, url, databases, per-step timings |
| `list_environments` | Live environments with url, owner, age and expiry |
| `run_sql(id, sql, database?)` | SQL in that environment's databases only (company by default; also system, docs) |
| `reset_environment(id)` | Back to how it was at creation (database snapshots) |
| `delete_environment(id)` | Stop the app, drop the databases and login, free the port |
| `refresh_golden_store(customer?)` | The nightly job, on demand |

Environments expire after 8 hours.

## Run it

| | |
| --- | --- |
| First time | copy `infra/aws/settings.example.sh` to `infra/aws/settings.sh` (git-ignored) and fill in your account, state bucket and host name |
| Create or update everything | `infra/aws/up.sh --allow-ip <your ip>` |
| Stop the host (no compute charge) | `infra/aws/vms.sh stop` (it also stops nightly at 7 PM Central) |
| Start it again | `infra/aws/vms.sh start` (the cache refills from S3 in the background) |
| Delete the host, keep S3 | `infra/aws/down.sh` |
| Delete everything | `infra/aws/down.sh --all` |
| Run the checks | `eval "$(infra/aws/info.sh --env)"; scripts/timing.py --skip-golden --skip-baseline` |
| Try it locally, no cloud | `scripts/local-e2e.sh up`, `scripts/mcp.sh list_customers`, `scripts/local-e2e.sh down` |

## Ticket Runner

A web app on the same host, `https://envorch.example.com:8443`, where Claude tests tickets end to end. Tickets live in
the app (a stand-in for Jira): write them with the template fields or as free text. Click **Run**, or tag a ticket
`ready-for-test`, and a Claude agent (Claude Opus 5.5 through the Anthropic SDK, server-side refusal fallback on)
creates environments on the reported and the fixed build, stages and checks data with SQL, drives the app in a browser,
takes annotated screenshots, deletes the environments and proposes a verdict (pass, fail or inconclusive). Each run
shows its status, cost, the verdict with its checks, every screenshot, and a trace of Claude's notes, every page action
and every SQL statement with its result. A tester approves or rejects it.

Code in `runner/` (Node, no build step). Ship a change with `infra/aws/deploy-runner.sh`. Its tickets and runs live on
the host in `C:\envorch\runner-data`. Put your own Anthropic API key in
Secrets Manager as `envorch/anthropic`.
