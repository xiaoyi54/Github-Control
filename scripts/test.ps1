<#
.SYNOPSIS
    Compile and run the self-tests (no administrator rights, no system proxy changes).
.DESCRIPTION
    Tests routing/PAC logic, backups and restore decisions, restart policy, log
    rotation/redaction, process identity checks, HTTP/SOCKS relay paths, limits
    and the health sentinel on loopback-only ports.
#>
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $root 'src'
$binDir = Join-Path $root 'tests\bin'
if (Test-Path $binDir) { Remove-Item -Recurse -Force $binDir }
New-Item -ItemType Directory -Path $binDir | Out-Null

$cscCandidates = @(
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
    (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw 'csc.exe not found (.NET Framework 4.x is required).' }

$testExe = Join-Path $binDir 'SelfTest.exe'
$sources = @(
    'AppLog.cs', 'AppPaths.cs', 'ProxyCore.cs', 'SystemProxy.cs', 'WarpRuntime.cs'
) | ForEach-Object { Join-Path $srcDir $_ }
$argsList = @(
    '/nologo', '/target:exe', '/codepage:65001', "/out:$testExe",
    '/reference:System.IO.Compression.dll',
    '/reference:System.IO.Compression.FileSystem.dll',
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Drawing.dll'
) + $sources + @(
    (Join-Path $srcDir 'LatencyTelemetry.cs'),
    (Join-Path $srcDir 'Diagnostics.cs'),
    (Join-Path $srcDir 'Dashboard.cs'),
    (Join-Path $srcDir 'Tray.cs'),
    (Join-Path $root 'tests\SelfTest.cs')
)
Write-Host 'Compiling self-tests ...'
& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw "Self-test compilation failed (exit code $LASTEXITCODE)" }

& $testExe
if ($LASTEXITCODE -ne 0) { throw "Self-tests failed (exit code $LASTEXITCODE)" }

$node = Get-Command node -ErrorAction SilentlyContinue
if ($node) {
    $pacPath = Join-Path $binDir 'pac-test.pac'
    & $testExe --write-pac $pacPath
    if ($LASTEXITCODE -ne 0) { throw 'Could not write PAC test file' }
    $pacJs = @'
const fs = require('fs');
const vm = require('vm');
const file = process.argv[2];
const ctx = {};
vm.createContext(ctx);
vm.runInContext(fs.readFileSync(file, 'utf8'), ctx);
if (typeof ctx.FindProxyForURL !== 'function') { console.error('PAC FAIL: FindProxyForURL missing'); process.exit(1); }
const proxy = 'PROXY 127.0.0.1:18086; DIRECT';
const cases = [
  ['github.com', proxy], ['api.github.com', proxy], ['raw.githubusercontent.com', proxy],
  ['ghcr.io', proxy], ['GITHUB.COM', proxy], ['github.com.', proxy],
  ['example.com', 'DIRECT'], ['notgithub.com', 'DIRECT'], ['github.com.evil.test', 'DIRECT']
];
let bad = 0;
for (const [host, want] of cases) {
  const got = ctx.FindProxyForURL('http://' + host + '/', host);
  if (got !== want) { console.error('PAC FAIL', host, 'expected', want, 'got', got); bad++; }
  else console.log('PAC PASS', host, '->', got);
}
process.exit(bad === 0 ? 0 : 1);
'@
    $pacJsPath = Join-Path $binDir 'pac-test.js'
    Set-Content -LiteralPath $pacJsPath -Value $pacJs -Encoding UTF8
    & $node.Source $pacJsPath $pacPath
    if ($LASTEXITCODE -ne 0) { throw 'PAC functional test failed' }
} else {
    Write-Host 'node not found; skipped PAC JavaScript execution test (C# string assertions still ran).'
}

$warpExe = Join-Path $root 'dist\warp-plus.exe'
$pinFile = Join-Path $root 'dist\dependencies\warp-plus.txt'
if ((Test-Path $warpExe) -and (Test-Path $pinFile)) {
    & $testExe --verify-warp $warpExe $pinFile
    if ($LASTEXITCODE -ne 0) { throw 'Packaged warp-plus failed pin verification' }
} else {
    Write-Host 'Packaged dist\warp-plus.exe not found; run build.ps1 -Package to test installed binary hashes.'
}

Write-Host 'All tests passed.'
