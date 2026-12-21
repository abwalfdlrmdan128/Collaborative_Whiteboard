$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Project = Join-Path $Root "SyncBoard\SyncBoard.Agent\SyncBoard.Agent.csproj"

dotnet run --project $Project -- @args
