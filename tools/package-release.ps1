<#
    Builds the release archive for The Forge.

    The Forge requires an installation-ready layout: whatever is inside the archive must drop
    straight into the SPT root folder with no rearranging. So the archive contains

        BepInEx/plugins/HighlightEnemies/HighlightEnemies.dll
        BepInEx/plugins/HighlightEnemies/highlightenemies.bundle
        LICENSE
        README.md

    Run from anywhere:  powershell -ExecutionPolicy Bypass -File tools\package-release.ps1
#>

$ErrorActionPreference = 'Stop'

$root    = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content (Join-Path $root 'HighlightEnemies.csproj'))).Project.PropertyGroup.Version |
           Where-Object { $_ } | Select-Object -First 1

if (-not $version) { throw 'Could not read <Version> from HighlightEnemies.csproj' }

Write-Host "Packaging HighlightEnemies $version"

# --- collect inputs -------------------------------------------------------
$dll    = Join-Path $root 'bin\Debug\net472\HighlightEnemies.dll'
$bundle = Join-Path $root 'unity\Build\highlightenemies.bundle'

foreach ($f in @($dll, $bundle)) {
    if (-not (Test-Path $f)) { throw "Missing required file: $f" }
}

# The bundle is only rebuilt when a shader changes, so warn rather than fail if it looks stale.
if ((Get-Item $bundle).LastWriteTime -lt (Get-Item $dll).LastWriteTime.AddDays(-7)) {
    Write-Warning 'The shader bundle is much older than the DLL. Rebuild it if you changed a shader.'
}

# --- stage ----------------------------------------------------------------
$stage = Join-Path $env:TEMP "he-release-$version"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }

$pluginDir = Join-Path $stage 'BepInEx\plugins\HighlightEnemies'
New-Item -ItemType Directory -Force -Path $pluginDir | Out-Null

Copy-Item $dll    $pluginDir
Copy-Item $bundle $pluginDir
Copy-Item (Join-Path $root 'LICENSE')   $stage
Copy-Item (Join-Path $root 'README.md') $stage

# --- zip ------------------------------------------------------------------
$outDir = Join-Path $root 'release'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$zip = Join-Path $outDir "Svanovsky-HighlightEnemies-$version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }

Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -CompressionLevel Optimal
Remove-Item $stage -Recurse -Force

$size = [math]::Round((Get-Item $zip).Length / 1KB, 1)
Write-Host ""
Write-Host "Built: $zip  ($size KB)"
Write-Host ""
Write-Host "Before uploading to The Forge:"
Write-Host "  1. Upload this zip to a GitHub Release and use that as the direct download link."
Write-Host "  2. Scan the zip (or the DLL) on virustotal.com and keep the result link -"
Write-Host "     a VirusTotal link is REQUIRED for every version containing executables."
Write-Host "  3. On the mod page, enable BOTH:"
Write-Host "       - 'Cheat-Like Mod Warning'  (this mod is a visual/ESP-style advantage)"
Write-Host "       - 'Contains AI Content'     (if any part was written with LLM assistance)"
Write-Host "  4. GUID on the mod page must be exactly: com.svanovsky.highlightenemies"
