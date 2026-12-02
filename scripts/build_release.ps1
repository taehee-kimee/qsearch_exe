# Build and Release Script for QuizHelper

$scriptDir = $PSScriptRoot
$projectDir = Join-Path $scriptDir "..\QuizHelper"
$releaseDir = Join-Path $scriptDir "..\Releases"

# The version lives in QuizHelper.csproj and nowhere else. The app reads the same
# value at runtime for its UI badge, so the two cannot drift apart.
$csprojPath = Join-Path $projectDir "QuizHelper.csproj"
$versionMatch = Select-String -Path $csprojPath -Pattern '<Version>([^<]+)</Version>'
if (-not $versionMatch) {
    Write-Host "No <Version> found in QuizHelper.csproj - set it before releasing." -ForegroundColor Red
    exit 1
}
$version = $versionMatch.Matches[0].Groups[1].Value.Trim()

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  QuizHelper Release Builder v$version" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host ""

# 1. Clean previous build
Write-Host "1. Cleaning previous build..." -ForegroundColor Yellow
if (Test-Path $releaseDir) {
    Remove-Item $releaseDir -Recurse -Force
}
# Clean publish directory to avoid stale files
if (Test-Path "$projectDir\publish") {
    Remove-Item "$projectDir\publish" -Recurse -Force
}
New-Item -ItemType Directory -Path $releaseDir | Out-Null

# 2. Publish Project
Write-Host "2. Publishing project..." -ForegroundColor Yellow
dotnet publish "$projectDir\QuizHelper.csproj" -c Release -o "$projectDir\publish"

if ($LASTEXITCODE -ne 0) {
    Write-Host "Publish failed!" -ForegroundColor Red
    exit 1
}

# Since v2.0.9 the standard app ships AI estimation that calls the AI with the user's OWN API key
# (Services/AiByokBackend.cs). Make sure that code is in, and that the password edition's
# server path (our /api/ask, built only by build_release_ai.ps1) is not.
$dllBytes = [System.IO.File]::ReadAllBytes("$projectDir\publish\QuizHelper.dll")
if (-not [System.Text.Encoding]::UTF8.GetString($dllBytes).Contains("AiByokBackend")) {
    Write-Host "The standard build has no own-key AI code - aborting." -ForegroundColor Red
    exit 1
}
if ([System.Text.Encoding]::Unicode.GetString($dllBytes).Contains("/api/ask")) {
    Write-Host "Password-edition server code (/api/ask) found in the standard build - aborting." -ForegroundColor Red
    exit 1
}

# 3. Create Package with Velopack
Write-Host "3. Creating Velopack release package..." -ForegroundColor Yellow

# Ensure vpk is installed
if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
    Write-Host "vpk tool not found. Installing..." -ForegroundColor Yellow
    dotnet tool install -g vpk
}

# Pack the release
vpk pack -u "QuizHelper" -v $version -p "$projectDir\publish" -o $releaseDir --mainExe "QuizHelper.exe"

if ($LASTEXITCODE -ne 0) {
    Write-Host "Packaging failed!" -ForegroundColor Red
    exit 1
}

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host "  Build Success!" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green
Write-Host "Setup file created at: $releaseDir\QuizHelper-win-Setup.exe"
Write-Host ""
