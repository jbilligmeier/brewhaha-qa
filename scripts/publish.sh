#!/usr/bin/env bash
# Publish everything self-contained for one runtime (default win-x64, the VMs; linux-x64 for local runs).
#   scripts/publish.sh [win-x64|linux-x64]
# Output: out/<rid>/builds/<build>/ (Brewhaha + FakeUpdater + build.txt), out/<rid>/orchestrator/, out/<rid>/seeder/
set -euo pipefail
rid="${1:-win-x64}"
root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/out/$rid"
export PATH="$HOME/.dotnet:$PATH" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
rm -rf "$out"
pub() { dotnet publish "$1" -c Release -r "$rid" --self-contained -p:PublishSingleFile=false -o "$2" "${@:3}" -v q -nologo >/dev/null; }

for build in 3.14.0 3.14.1; do
  dir="$out/builds/$build"
  pub "$root/src/Brewhaha" "$dir" -p:AppBuild="$build"
  pub "$root/src/FakeUpdater" "$dir"
  rm -f "$dir"/*.pdb
  printf '%s' "$build" > "$dir/build.txt"
done
pub "$root/src/Orchestrator" "$out/orchestrator"
pub "$root/seed/Seeder" "$out/seeder"
rm -f "$out"/orchestrator/*.pdb "$out"/seeder/*.pdb
echo "published to $out"
