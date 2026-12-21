param(
    [string]$Code1 = "DEMO-1111",
    [string]$Code2 = "DEMO-2222"
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Sln = Join-Path $Root "SyncBoard\SyncBoard.sln"
$Mvc = Join-Path $Root "SyncBoard\SyncBoard.MVC\SyncBoard.MVC.csproj"
$Agent = Join-Path $Root "SyncBoard\SyncBoard.Agent\SyncBoard.Agent.csproj"

Write-Host "Building SyncBoard solution..."
dotnet build $Sln -v minimal

Write-Host "Starting Central Server (InMemory) + 2 Local Agents..."
$procs = @()
try {
    $procs += Start-Process dotnet -ArgumentList @("run", "--project", $Mvc, "--no-build", "--launch-profile", "InMemory (no SQL Server)") -PassThru -NoNewWindow
    Start-Sleep -Seconds 3
    $procs += Start-Process dotnet -ArgumentList @("run", "--project", $Agent, "--no-build", "--", "--port", "17001", "--pairing-code", $Code1) -PassThru -NoNewWindow
    $procs += Start-Process dotnet -ArgumentList @("run", "--project", $Agent, "--no-build", "--", "--port", "17002", "--pairing-code", $Code2) -PassThru -NoNewWindow

    Write-Host ""
    Write-Host "===================================================================="
    Write-Host "  SyncBoard Live 2-User Demo Stack is RUNNING"
    Write-Host "===================================================================="
    Write-Host "  Web App        : https://localhost:5003"
    Write-Host "  Central Server : TCP 0.0.0.0:9000  |  UDP 0.0.0.0:9001"
    Write-Host "  User 1 Agent   : port 17001 | Pairing Code: $Code1"
    Write-Host "  User 2 Agent   : port 17002 | Pairing Code: $Code2"
    Write-Host "===================================================================="
    Write-Host "  Press Enter to stop the server and both agents cleanly."
    Read-Host | Out-Null
} finally {
    Write-Host "Stopping SyncBoard demo stack..."
    foreach ($p in $procs) {
        if ($p -and !$p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
}
