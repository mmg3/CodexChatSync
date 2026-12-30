#!/usr/bin/env bash
set -euo pipefail

RUNTIME="${1:-all}"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_ROOT="$ROOT/publish"

if [[ "$RUNTIME" == "all" ]]; then
  TARGETS=("linux-x64" "win-x64")
else
  TARGETS=("$RUNTIME")
fi

for RID in "${TARGETS[@]}"; do
  echo "=== Publishing GUI ($RID) ==="
  dotnet publish "$ROOT/src/CodexChatSync.App/CodexChatSync.App.csproj" \
    -c Release -r "$RID" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$OUT_ROOT/$RID/gui"

  echo "=== Publishing CLI ($RID) ==="
  dotnet publish "$ROOT/src/CodexChatSync.Cli/CodexChatSync.Cli.csproj" \
    -c Release -r "$RID" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$OUT_ROOT/$RID/cli"
done

echo "Done! Artifacts in: $OUT_ROOT"
