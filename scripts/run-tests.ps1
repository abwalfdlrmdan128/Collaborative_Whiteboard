$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Sln = Join-Path $Root "SyncBoard\SyncBoard.sln"

Write-Host "===================================================================="
Write-Host "  SyncBoard Automated Test Suite (Unit + Protocol + Real TCP/UDP)"
Write-Host "===================================================================="
dotnet test $Sln --logger "console;verbosity=normal" @args
