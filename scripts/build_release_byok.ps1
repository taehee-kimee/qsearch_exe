# Build and Release Script for the "my key" AI edition (Geukkaeng Jokbo AI, bring-your-own-key)
#
# Same source as the AI edition, built with -p:Edition=BYOK (AI_EDITION + AI_BYOK).
# Instead of our server (/api/ask) it calls Claude directly with the API key the user types in,
# so there is no password and the key owner pays for the AI.
# It is a separate app: package id QuizHelperAIKey, its own install folder, shortcut and update feed.
# Output goes to Releases_BYOK\ so the other editions' folders are never touched.
#
# Upload: this app updates itself from the qplay_search repo (same repo as the standard app; it only
# looks at QuizHelperAIKey packages there, see AiOnlySource in App.xaml.cs).
#   gh release create key-v<version> -R taehee-kimee/qplay_search --latest=false --title "<Korean app name> AI (my key) v<version>" Releases_BYOK/*
# --latest=false keeps the standard app as the repo's "latest release" (the web site links to it).
# Keep <ByokVersion> BELOW the standard <Version>: installed standard apps do not filter by package id
# and take the highest version number they find in that repo.

$scriptDir = $PSScriptRoot
$projectDir = Join-Path $scriptDir "..\QuizHelper"
$releaseDir = Join-Path $scriptDir "..\Releases_BYOK"
$publishDir = Join-Path $projectDir "publish_byok"

# This edition has its own version line, kept in QuizHelper.csproj as <ByokVersion>.
$csprojPath = Join-Path $projectDir "QuizHelper.csproj"
$versionMatch = Select-String -Path $csprojPath -Pattern '<ByokVersion>([^<]+)</ByokVersion>'
if (-not $versionMatch) {
    Write-Host "No <ByokVersion> found in QuizHelper.csproj - set it before releasing." -ForegroundColor Red
    exit 1
}
$version = $versionMatch.Matches[0].Groups[1].Value.Trim()

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  QuizHelper AI (my key) Release Builder v$version" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host ""

# 1. Clean previous publish output. Releases_BYOK is kept: vpk needs the previous
#    full package there to produce a delta for the next version.
Write-Host "1. Cleaning previous build..." -ForegroundColor Yellow
if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}
if (-not (Test-Path $releaseDir)) {
    New-Item -ItemType Directory -Path $releaseDir | Out-Null
}

# 2. Publish Project (my-key edition)
Write-Host "2. Publishing project (Edition=BYOK)..." -ForegroundColor Yellow
dotnet publish "$projectDir\QuizHelper.csproj" -c Release -p:Edition=BYOK -o $publishDir

if ($LASTEXITCODE -ne 0) {
    Write-Host "Publish failed!" -ForegroundColor Red
    exit 1
}

# Make sure the direct-to-Claude code really is in this build.
$dllText = [System.Text.Encoding]::UTF8.GetString([System.IO.File]::ReadAllBytes("$publishDir\QuizHelper.dll"))
if (-not $dllText.Contains("AiByokBackend")) {
    Write-Host "The published build has no my-key code - Edition=BYOK was not applied." -ForegroundColor Red
    exit 1
}

# 3. Create Package with Velopack
Write-Host "3. Creating Velopack release package..." -ForegroundColor Yellow

if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
    Write-Host "vpk tool not found. Installing..." -ForegroundColor Yellow
    dotnet tool install -g vpk
}

# The Korean title is built from character codes on purpose: Windows PowerShell 5.1 reads a
# BOM-less script as ANSI, which turned a literal Korean title into mojibake in the shortcut
# and app names (v1.0.0, first upload).
$title = (-join [char[]](0xADF8, 0xAE7D, 0xC871, 0xBCF4)) + " AI " + [char]0xB0B4 + " " + [char]0xD0A4
vpk pack -u "QuizHelperAIKey" -v $version -p $publishDir -o $releaseDir --mainExe "QuizHelper.exe" --packTitle $title --icon "$projectDir\icon.ico"

if ($LASTEXITCODE -ne 0) {
    Write-Host "Packaging failed!" -ForegroundColor Red
    exit 1
}

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host "  Build Success!" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green
Write-Host "Setup file created at: $releaseDir\QuizHelperAIKey-win-Setup.exe"
Write-Host ""
