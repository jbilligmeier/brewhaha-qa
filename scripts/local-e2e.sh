#!/usr/bin/env bash
# Local end-to-end run on Linux: two SQL Server containers stand in for sim-source and sim-envhost, folders stand in
# for the share, and the Orchestrator runs as a plain process. Small databases (--size-gb, default 0.05) so it's quick.
#   scripts/local-e2e.sh up        start SQL, seed, start the orchestrator (leaves it running)
#   scripts/local-e2e.sh down      stop everything and remove the containers and work folder
# Then: scripts/mcp.sh <tool> '<json args>'   (uses out/e2e/mcp.env)
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
work="$root/out/e2e"
size_gb="${SIZE_GB:-0.05}"
image="mcr.microsoft.com/mssql/server:2022-latest"

down() {
  docker rm -f envorch-orch envorch-src envorch-host >/dev/null 2>&1 || true
  docker network rm envorch >/dev/null 2>&1 || true
  # Files the SQL containers wrote are owned by their user; remove them from inside a container.
  [ -d "$work" ] && docker run --rm -v "$work:/w" --entrypoint /bin/sh "$image" -c 'rm -rf /w/* /w/.[!.]*' >/dev/null 2>&1 || true
  rm -rf "$work"
}

if [ "${1:-}" = "down" ]; then down; echo "down"; exit 0; fi

down
mkdir -p "$work"/{share,sourcebak,golden,staging,envs,cache,attachgolden,attachdata}
chmod -R 777 "$work"
pw="Sa1!$(openssl rand -hex 12)"
docker network create envorch >/dev/null
for c in src:14331:/bak:sourcebak host:14332:/golden:golden; do
  IFS=: read -r name port mnt dir <<<"$c"
  extra=()
  [ "$name" = host ] && extra=(-v "$work/staging:/staging" -v "$work/attachgolden:/attachgolden" -v "$work/attachdata:/attachdata")
  docker run -d --name "envorch-$name" --network envorch -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD="$pw" -e MSSQL_PID=Developer \
    -p "127.0.0.1:$port:1433" -v "$work/$dir:$mnt" "${extra[@]}" "$image" >/dev/null
done
src="Server=localhost,14331;User ID=sa;Password=$pw;TrustServerCertificate=True;Encrypt=False"
host="Server=localhost,14332;User ID=sa;Password=$pw;TrustServerCertificate=True;Encrypt=False"
for port in 14331 14332; do
  for i in $(seq 1 60); do
    (echo > /dev/tcp/127.0.0.1/$port) 2>/dev/null && docker logs "envorch-$([ $port = 14331 ] && echo src || echo host)" 2>&1 | grep -q "Recovery is complete" && break
    sleep 2
  done
done

[ -d "$root/out/linux-x64/builds" ] || "$root/scripts/publish.sh" linux-x64
echo "seeding ($size_gb GB per company database)..."
"$root/out/linux-x64/seeder/Seeder" --sql "$src" --share "$work/share" --builds "$root/out/linux-x64/builds" \
  --ini-server "envorch-src" --size-gb "$size_gb"

key="$(openssl rand -hex 16)"
cat > "$work/mcp.env" <<EOF
MCP_URL=http://localhost:8790/mcp
MCP_KEY=$key
EOF
# The orchestrator runs in a container as the same user SQL Server's containers use (10001), so it can read the
# backup files they write (mode 640). Same paths inside and out. It reaches SQL by container name.
docker run -d --name envorch-orch --network envorch --user 10001:10001 -w "$work" \
  -p 127.0.0.1:8790:8790 -p 127.0.0.1:9000-9020:9000-9020 \
  -v "$work:$work" -v "$root/out/linux-x64:$root/out/linux-x64:ro" \
  -e ASPNETCORE_URLS="http://0.0.0.0:8790" \
  -e Orchestrator__HostSqlConnectionString="${host/localhost,14332/envorch-host}" \
  -e Orchestrator__HostSqlServerForApps="envorch-host" \
  -e Orchestrator__SourceSqlConnectionString="${src/localhost,14331/envorch-src}" \
  -e Orchestrator__ShareRoot="$work/share" \
  -e Orchestrator__SourceBackupDirForSql="/bak" \
  -e Orchestrator__SourceBackupShare="$work/sourcebak" \
  -e Orchestrator__GoldenRoot="$work/golden" \
  -e Orchestrator__GoldenRootForSql="/golden" \
  -e Orchestrator__StagingRoot="$work/staging" \
  -e Orchestrator__StagingRootForSql="/staging" \
  -e Orchestrator__BuildCacheRoot="$work/cache" \
  -e Orchestrator__EnvironmentsRoot="$work/envs" \
  -e Orchestrator__SqlDataDirForSql="/var/opt/mssql/data" \
  -e Orchestrator__PublicHost="localhost" \
  -e Orchestrator__AttachGoldenRoot="$work/attachgolden" \
  -e Orchestrator__AttachGoldenRootForSql="/attachgolden" \
  -e Orchestrator__AttachDataRoot="$work/attachdata" \
  -e Orchestrator__AttachDataRootForSql="/attachdata" \
  -e Orchestrator__PortRangeEnd=9020 \
  -e "Orchestrator__ApiKeys__$key=local-tester" \
  mcr.microsoft.com/dotnet/runtime-deps:10.0 "$root/out/linux-x64/orchestrator/Orchestrator" >/dev/null
for i in $(seq 1 30); do curl -sf http://localhost:8790/healthz >/dev/null && break; sleep 1; done
curl -sf http://localhost:8790/healthz >/dev/null && echo "orchestrator up on :8790" || { docker logs --tail 20 envorch-orch; exit 1; }
