<#
.SYNOPSIS
    Build GitHubProxy.exe and Watchdog.exe from the C# sources.
.DESCRIPTION
    Uses the C# compiler (csc.exe) that ships with .NET Framework 4.x on Windows 10/11,
    so no Visual Studio or .NET SDK is required. Output goes to dist\.
.PARAMETER Package
    Also downloads the pinned warp-plus release, verifies its SHA-256 hashes and packages
    everything into dist\GitHub-Control-win-x64.zip plus dist\SHA256SUMS.txt.
.PARAMETER WarpArchive
    Optional path to a previously downloaded pinned warp-plus zip. It is still verified
    against the SHA-256 in dependencies\warp-plus.txt; useful for offline/repeat builds.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build.ps1
    powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Package
#>
[CmdletBinding()]
param(
    [switch]$Package,
    [string]$WarpArchive
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $root 'src'
$distDir = Join-Path $root 'dist'
$pinPath = Join-Path $root 'dependencies\warp-plus.txt'

function Get-Sha256Lower([string]$Path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Read-Pin([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { throw "Pin file not found: $Path" }
    $map = @{}
    foreach ($raw in Get-Content -LiteralPath $Path -Encoding UTF8) {
        $line = $raw.Trim()
        if ($line.Length -eq 0 -or $line.StartsWith('#')) { continue }
        $i = $line.IndexOf('=')
        if ($i -gt 0) { $map[$line.Substring(0, $i).Trim()] = $line.Substring($i + 1).Trim() }
    }
    return $map
}

# ---- 1. Locate csc.exe (.NET Framework 4.x) ----
$cscCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) {
    throw 'csc.exe not found (.NET Framework 4.x is required). Please run this on Windows 10/11.'
}
Write-Host "Compiler: $csc"

$pin = Read-Pin $pinPath
foreach ($key in @('version', 'url', 'zip_sha256', 'exe_sha256')) {
    if (-not $pin.ContainsKey($key) -or [string]::IsNullOrWhiteSpace($pin[$key])) { throw "Pin file is missing $key" }
}

# ---- 2. Prepare output directory ----
if (Test-Path $distDir) { Remove-Item -Recurse -Force $distDir }
New-Item -ItemType Directory -Path $distDir | Out-Null
New-Item -ItemType Directory -Path (Join-Path $distDir 'dependencies') | Out-Null
New-Item -ItemType Directory -Path (Join-Path $distDir 'licenses') | Out-Null
Copy-Item -LiteralPath $pinPath -Destination (Join-Path $distDir 'dependencies\warp-plus.txt')
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination $distDir
Copy-Item -LiteralPath (Join-Path $root 'licenses\warp-plus-LICENSE') -Destination (Join-Path $distDir 'licenses')

$commonSources = @(
    'AppLog.cs', 'AppPaths.cs', 'ProxyCore.cs', 'SystemProxy.cs', 'WarpRuntime.cs'
) | ForEach-Object { Join-Path $srcDir $_ }

# ---- 3. Build GitHubProxy.exe ----
$proxyExe = Join-Path $distDir 'GitHubProxy.exe'
$proxyArgs = @(
    '/nologo', '/optimize+', '/target:exe', '/codepage:65001',
    "/out:$proxyExe",
    '/reference:System.IO.Compression.dll',
    '/reference:System.IO.Compression.FileSystem.dll',
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll'
) + $commonSources + @(
    (Join-Path $srcDir 'LatencyTelemetry.cs'),
    (Join-Path $srcDir 'Diagnostics.cs'),
    (Join-Path $srcDir 'Dashboard.cs'),
    (Join-Path $srcDir 'GitHubProxy.cs'),
    (Join-Path $srcDir 'Tray.cs')
)
Write-Host 'Building GitHubProxy.exe ...'
& $csc @proxyArgs
if ($LASTEXITCODE -ne 0) { throw "Building GitHubProxy.exe failed (exit code $LASTEXITCODE)" }

# ---- 4. Build Watchdog.exe ----
$watchdogExe = Join-Path $distDir 'Watchdog.exe'
$watchdogArgs = @(
    '/nologo', '/optimize+', '/target:winexe', '/codepage:65001',
    "/out:$watchdogExe",
    '/reference:System.IO.Compression.dll',
    '/reference:System.IO.Compression.FileSystem.dll'
) + $commonSources + @((Join-Path $srcDir 'Watchdog.cs'))
Write-Host 'Building Watchdog.exe ...'
& $csc @watchdogArgs
if ($LASTEXITCODE -ne 0) { throw "Building Watchdog.exe failed (exit code $LASTEXITCODE)" }

Write-Host "Build finished: $proxyExe, $watchdogExe"

# ---- 5. Optional: install pinned warp-plus and package ----
if ($Package) {
    $warpZipPath = Join-Path $distDir 'warp-plus_windows-amd64.zip'
    if ($WarpArchive) {
        if (-not (Test-Path -LiteralPath $WarpArchive)) { throw "WarpArchive not found: $WarpArchive" }
        Copy-Item -LiteralPath $WarpArchive -Destination $warpZipPath -Force
        Write-Host "Using local warp-plus archive: $WarpArchive"
    } else {
        Write-Host "Downloading pinned warp-plus v$($pin['version']): $($pin['url'])"
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $pin['url'] -OutFile $warpZipPath -UseBasicParsing
    }
    $actualZipHash = Get-Sha256Lower $warpZipPath
    if ($actualZipHash -ne $pin['zip_sha256']) {
        Remove-Item -LiteralPath $warpZipPath -Force -ErrorAction SilentlyContinue
        throw "warp-plus archive SHA-256 mismatch. Expected $($pin['zip_sha256']), got $actualZipHash"
    }

    $warpStage = Join-Path $distDir 'warp-stage'
    Expand-Archive -LiteralPath $warpZipPath -DestinationPath $warpStage -Force
    $warpExe = Get-ChildItem -LiteralPath $warpStage -Recurse -Filter 'warp-plus*.exe' | Select-Object -First 1
    if (-not $warpExe) { throw 'warp-plus.exe not found in the verified archive' }
    $actualExeHash = Get-Sha256Lower $warpExe.FullName
    if ($actualExeHash -ne $pin['exe_sha256']) {
        throw "warp-plus.exe SHA-256 mismatch. Expected $($pin['exe_sha256']), got $actualExeHash"
    }
    Copy-Item -LiteralPath $warpExe.FullName -Destination (Join-Path $distDir 'warp-plus.exe') -Force
    Remove-Item -Recurse -Force $warpStage
    Remove-Item -LiteralPath $warpZipPath -Force

    $packageStage = Join-Path $distDir 'package-stage'
    New-Item -ItemType Directory -Path $packageStage | Out-Null
    Copy-Item -LiteralPath (Join-Path $distDir 'GitHubProxy.exe') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $distDir 'Watchdog.exe') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $distDir 'warp-plus.exe') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination $packageStage
    Copy-Item -LiteralPath (Join-Path $distDir 'dependencies') -Destination $packageStage -Recurse
    Copy-Item -LiteralPath (Join-Path $distDir 'licenses') -Destination $packageStage -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'docs') -Destination $packageStage -Recurse

    $packageZip = Join-Path $distDir 'GitHub-Control-win-x64.zip'
    Compress-Archive -Path (Join-Path $packageStage '*') -DestinationPath $packageZip -Force
    Remove-Item -Recurse -Force $packageStage

    $sums = @()
    foreach ($name in @('GitHub-Control-win-x64.zip', 'GitHubProxy.exe', 'Watchdog.exe', 'warp-plus.exe')) {
        $artifact = Join-Path $distDir $name
        $sums += "$((Get-Sha256Lower $artifact))  $name"
    }
    $sums | Set-Content -LiteralPath (Join-Path $distDir 'SHA256SUMS.txt') -Encoding ASCII
    Write-Host "Package created: $packageZip"
    Write-Host 'Checksums written to: dist\SHA256SUMS.txt'
}

Write-Host 'Done.'
