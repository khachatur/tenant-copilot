$ErrorActionPreference = "Stop"

Write-Host "Starting Aspire Dashboard (OpenTelemetry UI) via Docker Compose..." -ForegroundColor Cyan
docker compose up -d aspire-dashboard

Write-Host ""
Write-Host "Aspire Dashboard UI : http://localhost:18888" -ForegroundColor Green
Write-Host "OTLP gRPC Endpoint  : http://localhost:4317" -ForegroundColor Green
Write-Host ""
Write-Host "Run the API now to stream traces, metrics, and logs:" -ForegroundColor Cyan
Write-Host "  dotnet run --project src/TenantCopilot.Api"
