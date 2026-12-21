param(
    [switch]$InMemory
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Project = Join-Path $Root "SyncBoard\SyncBoard.MVC\SyncBoard.MVC.csproj"

if ($InMemory) {
    Write-Host "Starting SyncBoard server in InMemory mode (no SQL Server required)..."
    dotnet run --project $Project --launch-profile "InMemory (no SQL Server)"
} else {
    Write-Host "Starting SyncBoard server with configured storage provider..."
    dotnet run --project $Project --launch-profile "https"
}
