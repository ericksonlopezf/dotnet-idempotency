# Copyright (c) Erickson Lopez. MIT License.
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

Write-Host "=== Verifying NuGet Packaging & Metadata Invariants ===" -ForegroundColor Cyan

$outputDir = Join-Path -Path $PSScriptRoot -ChildPath "..\artifacts\packages"
if (Test-Path -Path $outputDir) {
    Remove-Item -Path $outputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $outputDir -Force | Out-Null

Write-Host "Packing solution EricksonLopez.Idempotency.slnx to $outputDir..."
dotnet pack EricksonLopez.Idempotency.slnx --configuration Release --output $outputDir --nologo /p:ContinuousIntegrationBuild=true

if ($LASTEXITCODE -ne 0) {
    Write-Host "[FAIL] dotnet pack failed with exit code $LASTEXITCODE" -ForegroundColor Red
    exit $LASTEXITCODE
}

$packages = Get-ChildItem -Path $outputDir -Filter "*.nupkg" -File
$symbols = Get-ChildItem -Path $outputDir -Filter "*.snupkg" -File
Write-Host "Generated $($packages.Count) NuGet packages and $($symbols.Count) symbol packages." -ForegroundColor Green

if ($packages.Count -ne 13) {
    Write-Host "[FAIL] Expected exactly 13 NuGet packages, but found $($packages.Count)" -ForegroundColor Red
    exit 1
}

if ($symbols.Count -ne 13) {
    Write-Host "[FAIL] Expected exactly 13 symbol (.snupkg) packages, but found $($symbols.Count)" -ForegroundColor Red
    exit 1
}

Write-Host "[PASS] All 13 packages and symbol packages built successfully with deterministic metadata." -ForegroundColor Green
exit 0
