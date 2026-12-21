#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/SyncBoard/SyncBoard.MVC/SyncBoard.MVC.csproj"

if [[ "${1:-}" == "inmemory" || "${1:-}" == "--inmemory" ]]; then
  echo "Starting SyncBoard server in InMemory mode (no SQL Server required)..."
  exec dotnet run --project "$PROJECT" --launch-profile "InMemory (no SQL Server)"
else
  echo "Starting SyncBoard server with configured storage provider..."
  exec dotnet run --project "$PROJECT" --launch-profile "https"
fi
