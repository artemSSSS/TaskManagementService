# PowerShell script to run and verify Task 2 (PostgreSQL in Docker).
# Usage: powershell -ExecutionPolicy Bypass -File run.ps1
# docker compose writes progress to stderr, so calls are wrapped in cmd /c
# to prevent PowerShell from treating stderr as errors.
$Dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Compose = "docker compose -f `"$Dir\docker-compose.yml`""

Write-Host "=== Task 2: starting PostgreSQL and running tests ===" -ForegroundColor Cyan

# Stop any previous run (if present), remove the data volume
cmd /c "$Compose down -v >nul 2>&1"

# Start Postgres + tester (db\*.sql scripts are applied automatically)
cmd /c "$Compose up --build --abort-on-container-exit"
$exit = $LASTEXITCODE

Write-Host ""
if ($exit -eq 0) {
    Write-Host "DONE: function created and all tests passed (PASS)." -ForegroundColor Green
} else {
    Write-Host "ERROR: tests exited with code $exit — see output above." -ForegroundColor Red
}
cmd /c "$Compose down -v >nul 2>&1"
exit $exit