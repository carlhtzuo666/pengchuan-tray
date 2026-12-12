param(
  [switch]$SkipSign
)

# Build, sign and package the ONE distributable variant of the tray helper.
#
# Why exactly one variant (2026-12-07 decision):
#   Measured download sizes (zip) of every shape we used to ship:
#     framework-dependent single file  15.1 MB   (needs .NET 10 Desktop Runtime)
#     self-contained single file       56.1 MB   (extracts everything to %TEMP%)
#     self-contained loose, 232 files  61.9 MB
#     self-contained + natives beside  56.4 MB   <- chosen
#   The old split existed because self-contained used to be much bigger. Now the
#   native ASR libraries dominate, so the shapes differ by only a few MB, while
#   two real failure modes remain for users:
#     * framework-dependent => must install .NET 10 Desktop Runtime first;
#     * single-file bundling => extracts into %TEMP%, which enterprise EDR
#       (Sentinel etc.) flags; that is exactly what the old "compatible"
#       variant was invented to dodge.
#   Shipping the chosen shape removes BOTH problems at the same download size,
#   so the separate "standard" and "compatible" variants are gone.
#
# Output: dist\<version>\ and dist\PengchuanTray-<version>-x64.zip containing
#   PengchuanTray.exe        self-contained, signed
#   onnxruntime.dll          native, loaded from beside the exe (no extraction)
#   sherpa-onnx-c-api.dll    native, same
#   <usage>.txt              end-user instructions
#   SHA256SUMS.txt           integrity values for IT
#
# Notes:
#   * Pure ASCII on purpose: Windows PowerShell 5.1 decodes non-BOM UTF-8 as GBK,
#     which mangles Chinese literals and breaks Join-Path.
#   * Chinese display names are built from code points for the same reason.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)

$dotnet = 'D:\dotnet-sdk\dotnet.exe'
if (-not (Test-Path $dotnet)) {
  $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
  if (-not $cmd) { throw 'dotnet SDK not found (expected at D:\dotnet-sdk\dotnet.exe)' }
  $dotnet = $cmd.Source
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# A tray started through the dotnet host keeps PengchuanTray.dll locked and
# MSBuild then fails with MSB3027 "file is locked by .NET Host".
function Stop-RunningTray {
  $stopped = 0
  Get-Process -Name 'PengchuanTray' -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_.Kill(); $stopped++ } catch { }
  }
  Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -match 'PengchuanTray' } | ForEach-Object {
      try { Stop-Process -Id $_.ProcessId -Force -ErrorAction Stop; $stopped++ } catch { }
    }
  if ($stopped -gt 0) {
    Write-Host "== stopped $stopped running tray process(es) to release file locks =="
    Start-Sleep -Seconds 2
  }
}
Stop-RunningTray

# Version comes from the csproj (single source of truth, no duplicated literal).
[xml]$proj = Get-Content (Join-Path $root 'PengchuanTray.csproj')
$version = ($proj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { throw 'cannot read <Version> from PengchuanTray.csproj' }

$outRoot = Join-Path $root "dist\$version"
if (Test-Path $outRoot) { Remove-Item $outRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $outRoot | Out-Null

Write-Host "== publish $version (self-contained, natives beside exe) =="
# -p:IncludeNativeLibrariesForSelfExtract=false keeps onnxruntime / sherpa beside
# the exe instead of unpacking them to %TEMP% at startup. That is the single most
# important flag for enterprise EDR; do not turn it back on.
# `$null = &` swallows dotnet stdout so it does not leak into this scope.
$null = & $dotnet publish (Join-Path $root 'PengchuanTray.csproj') `
  -c Release -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=false `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none `
  -o $outRoot

$exe = Join-Path $outRoot 'PengchuanTray.exe'
if (-not (Test-Path $exe)) { throw "publish produced no exe in $outRoot" }
$natives = @('onnxruntime.dll', 'sherpa-onnx-c-api.dll')
foreach ($n in $natives) {
  if (-not (Test-Path (Join-Path $outRoot $n))) {
    throw "publish did not emit $n beside the exe (self-extract flag changed?)"
  }
}

if (-not $SkipSign) {
  Write-Host '== sign =='
  & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'scripts\sign-tray.ps1') -Path $exe
  if ($LASTEXITCODE -ne 0) { throw 'sign failed' }
  $sig = Get-AuthenticodeSignature -LiteralPath $exe
  Write-Host "   signature: $($sig.Status)  subject: $($sig.SignerCertificate.Subject)"
  if ($sig.Status -ne 'Valid') { throw "signature not valid: $($sig.Status)" }
}
else {
  Write-Host '== sign skipped (artifact stays UNSIGNED and will be flagged by antivirus) =='
}

# End-user instructions. Copied as bytes from an ASCII-named source so this
# script contains no non-ASCII literal; display name is built from code points:
#   U+4F7F U+7528 U+8BF4 U+660E  => "usage instructions"
$usageName = [string]::Concat([char]0x4F7F, [char]0x7528, [char]0x8BF4, [char]0x660E, '.txt')
Copy-Item (Join-Path $root 'scripts\readme-single.txt') (Join-Path $outRoot $usageName) -Force

# One-click "remove network mark" helper. Windows marks downloaded files with
# Mark-of-the-Web, which is what makes SmartScreen block the exe; unblocking the
# folder once removes the prompt for good. Display name code points:
#   U+9996 U+6B21 U+8FD0 U+884C "-" U+89E3 U+9664 U+9501 U+5B9A ".cmd"
# The .cmd itself is stored GBK-encoded (cmd.exe parses it as the OEM code page),
# so it is copied byte-for-byte, never re-encoded here.
$unblockName = [string]::Concat([char]0x9996, [char]0x6B21, [char]0x8FD0, [char]0x884C,
  [char]0x2D, [char]0x89E3, [char]0x9664, [char]0x9501, [char]0x5B9A, '.cmd')
Copy-Item (Join-Path $root 'scripts\unblock-first.cmd') (Join-Path $outRoot $unblockName) -Force

Write-Host '== clear Mark-of-the-Web =='
Get-ChildItem $outRoot -Recurse -File | ForEach-Object {
  try { Unblock-File -LiteralPath $_.FullName -ErrorAction SilentlyContinue } catch { }
}

Write-Host '== checksums =='
$sums = Join-Path $outRoot 'SHA256SUMS.txt'
$lines = @()
Get-ChildItem $outRoot -Recurse -File | Sort-Object Name | ForEach-Object {
  $lines += "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
}
# Must be UTF-8 WITH BOM, not ASCII: one of the filenames is Chinese, and
# -Encoding ASCII silently turns it into "????.txt", which makes the checksum
# file useless for verification. BOM keeps it readable by certutil / notepad.
[System.IO.File]::WriteAllLines($sums, $lines, (New-Object System.Text.UTF8Encoding($true)))

Write-Host '== package =='
$zipName = "PengchuanTray-$version-x64.zip"
$zipPath = Join-Path $root "dist\$zipName"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $outRoot '*') -DestinationPath $zipPath -CompressionLevel Optimal
try { Unblock-File -LiteralPath $zipPath -ErrorAction SilentlyContinue } catch { }

$zipMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host ''
Write-Host "Artifacts : $outRoot"
Write-Host "Zip       : $zipPath  ($zipMb MB)"
Write-Host "Checksums : $sums"
Write-Host ''
Write-Host 'Verify:'
Write-Host '  Get-AuthenticodeSignature .\PengchuanTray.exe   # expect Status=Valid'
Write-Host '  Get-FileHash -Algorithm SHA256 .\PengchuanTray.exe'
