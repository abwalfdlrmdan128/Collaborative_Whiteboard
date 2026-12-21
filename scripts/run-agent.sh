#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/SyncBoard/SyncBoard.Agent/SyncBoard.Agent.csproj"

exec dotnet run --project "$PROJECT" -- "$@"
