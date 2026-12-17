#!/usr/bin/env bash
# Synthetic, in-process: real owner gateway + proxy relay, no network or media files.
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_PROCESSOR_COUNT="${DOTNET_PROCESSOR_COUNT:-3}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
if [[ -z "${DOTNET:-}" ]]; then
    DOTNET="$(command -v dotnet || printf '%s' "$HOME/.dotnet/dotnet")"
fi
"$DOTNET" test Tests --no-restore -c Release -m:1 --filter 'FullyQualifiedName~PlaybackCache'
node --test Web/tests/federation-playback-cache.test.js
