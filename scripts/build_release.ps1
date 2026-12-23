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

# Since v2.1.0 the screen text is read with bundled PaddleOCR ONNX models. Without them the app
# silently falls back to Windows OCR, so a package missing them must not ship.
foreach ($f in @("det.onnx", "rec.onnx", "dict.txt", "hanja_rec.onnx", "hanja_dict.txt")) {
    if (-not (Test-Path "$projectDir\publish\ocr_models\$f")) {
        Write-Host "OCR model file missing from the build: ocr_models\$f - aborting." -ForegroundColor Red
        exit 1
    }
}
if (-not (Test-Path "$projectDir\publish\runtimes\win-x64\native\onnxruntime.dll")) {
    Write-Host "onnxruntime.dll (win-x64) missing from the build - aborting." -ForegroundColor Red
    exit 1
}

# The onnxruntime package also drops Android/iOS/Linux/macOS binaries and import libraries into
# the publish folder (~150 MB). A Windows app never loads them - leave them out of the package.
Get-ChildItem "$projectDir\publish\runtimes" -Directory | Where-Object { $_.Name -notlike "win-*" } | Remove-Item -Recurse -Force
Get-ChildItem "$projectDir\publish\runtimes" -Recurse -Filter *.lib | Remove-Item -Force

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
