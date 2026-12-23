$ErrorActionPreference = "Stop"

Write-Host "Starting Qdrant container via Docker Compose..." -ForegroundColor Cyan
docker compose up -d qdrant

$readyUrl = "http://localhost:6333/readyz"
$maxAttempts = 30
$ready = $false

for ($i = 1; $i -le $maxAttempts; $i++) {
    try {
        $resp = Invoke-WebRequest -Uri $readyUrl -UseBasicParsing -TimeoutSec 2
        if ($resp.StatusCode -eq 200) {
            $ready = $true
            break
        }
    } catch {
        Start-Sleep -Seconds 1
    }
}

if (-not $ready) {
    throw "Qdrant did not become ready at $readyUrl within $maxAttempts seconds."
}

Write-Host "Qdrant is ready! Running live integration tests..." -ForegroundColor Green
$env:RUN_LIVE_QDRANT_TESTS = "true"
try {
    dotnet test --filter "FullyQualifiedName~QdrantLiveIntegrationTests" --verbosity normal
} finally {
    Remove-Item Env:RUN_LIVE_QDRANT_TESTS -ErrorAction SilentlyContinue
}

Write-Host "Live Qdrant verification complete." -ForegroundColor Green
