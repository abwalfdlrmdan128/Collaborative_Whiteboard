#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SLN="$ROOT/SyncBoard/SyncBoard.sln"

echo "===================================================================="
echo "  SyncBoard Automated Test Suite (Unit + Protocol + Real TCP/UDP)"
echo "===================================================================="
echo ""

dotnet test "$SLN" --logger "console;verbosity=normal" "$@"
