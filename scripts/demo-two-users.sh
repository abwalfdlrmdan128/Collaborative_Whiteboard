#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SLN="$ROOT/SyncBoard/SyncBoard.sln"
MVC="$ROOT/SyncBoard/SyncBoard.MVC/SyncBoard.MVC.csproj"
AGENT="$ROOT/SyncBoard/SyncBoard.Agent/SyncBoard.Agent.csproj"

CODE1="${SYNCBOARD_CODE1:-DEMO-1111}"
CODE2="${SYNCBOARD_CODE2:-DEMO-2222}"

PIDS=()
cleanup() {
  echo ""
  echo "Stopping SyncBoard demo stack..."
  for pid in "${PIDS[@]:-}"; do
    kill "$pid" 2>/dev/null || true
  done
  wait 2>/dev/null || true
  echo "Done."
}
trap cleanup INT TERM EXIT

echo "Building SyncBoard solution..."
dotnet build "$SLN" -v minimal

echo ""
echo "Starting Central Server (InMemory) + 2 Local Agents..."
dotnet run --project "$MVC" --no-build --launch-profile "InMemory (no SQL Server)" > /tmp/syncboard-server.log 2>&1 &
PIDS+=($!)

# Wait briefly for HTTP + TCP + UDP ports to come up
for _ in $(seq 1 30); do
  if curl -sk -o /dev/null https://localhost:5003 2>/dev/null; then
    break
  fi
  sleep 0.3
done

dotnet run --project "$AGENT" --no-build -- --port 17001 --pairing-code "$CODE1" > /tmp/syncboard-agent1.log 2>&1 &
PIDS+=($!)

dotnet run --project "$AGENT" --no-build -- --port 17002 --pairing-code "$CODE2" > /tmp/syncboard-agent2.log 2>&1 &
PIDS+=($!)

sleep 1

cat <<EOF

====================================================================
  SyncBoard Live 2-User Demo Stack is RUNNING
====================================================================
  Web App        : https://localhost:5003
  Central Server : TCP 0.0.0.0:9000  |  UDP 0.0.0.0:9001

  User 1 (Normal browser)
    Agent Port   : 17001
    Pairing Code : $CODE1

  User 2 (Incognito / 2nd browser)
    Agent Port   : 17002
    Pairing Code : $CODE2
    Tip: Click "Copy User-2 Link" in the Room Created page or
         in the Network Inspector (?agentPort=17002 is automatic!)

  Logs:
    /tmp/syncboard-server.log
    /tmp/syncboard-agent1.log
    /tmp/syncboard-agent2.log
====================================================================
  Press Ctrl+C to stop the server and both agents cleanly.

EOF

wait
