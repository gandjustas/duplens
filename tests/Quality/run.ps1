$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    node tests/Quality/generate.mjs
    if ($LASTEXITCODE) { throw 'Corpus generation failed' }
    dotnet run --project artifacts/quality-checks/Checks.csproj -c Release
    if ($LASTEXITCODE) { throw 'Independent labels failed' }
    dotnet build artifacts/quality/Corpus.csproj -c Release -warnaserror
    if ($LASTEXITCODE) { throw 'Corpus compilation failed' }
    dotnet build tests/Quality/Quality.csproj -c Release -warnaserror
    if ($LASTEXITCODE) { throw 'Runner compilation failed' }
    dotnet tests/Quality/bin/Release/net10.0/Quality.dll
    if ($LASTEXITCODE) { throw 'Evaluation failed' }
    node tests/Quality/metrics.mjs
    if ($LASTEXITCODE) { throw 'Scoring failed' }
} finally {
    Pop-Location
}
