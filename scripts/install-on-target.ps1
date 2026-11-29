# 贴传 · 目标机一键安装脚本（在要安装的电脑上以管理员运行）
#
# 做四件事：
#   1. 把签名证书公钥装进「受信任人」（否则 MSIX 会因证书链不受信任而安装失败 0x800B0109）
#   2. 安装 MSIX 包（签名安装，非开发者模式松散注册）
#   3. 写 HKCU\Software\PengchuanTray\SendCommand，让右键菜单的 COM 扩展能定位托盘 exe
#   4. 校验：包状态、签名类型、扩展注册、右键菜单注册表项
#
# 用法（管理员）：
#   powershell -ExecutionPolicy Bypass -File .\install-on-target.ps1
#   powershell -ExecutionPolicy Bypass -File .\install-on-target.ps1 -TrayExe "D:\Apps\贴传\PengchuanTray.exe"
#
# 参数说明：
#   -TrayExe  托盘程序路径。右键菜单点下去会用它 --send 传文件；
#             不传则在常见位置自动探测，探测不到会提示，功能仍可手动在托盘里用。

[CmdletBinding()]
param(
  [string]$MsixPath = '',
  [string]$CerPath = '',
  [string]$TrayExe = ''
)

$ErrorActionPreference = 'Stop'
$here = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }

# ---- 管理员检查 ----
$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()
).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
  Write-Host '× 需要管理员权限：请右键「开始」→「终端(管理员)」后重新运行本脚本。' -ForegroundColor Red
  exit 1
}

# ---- 自动定位文件 ----
if (-not $MsixPath) {
  $hit = Get-ChildItem $here -Filter 'PengchuanTray-*-x64.msix' -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending | Select-Object -First 1
  if (-not $hit) { Write-Host "× 当前目录没有 MSIX：$here" -ForegroundColor Red; exit 1 }
  $MsixPath = $hit.FullName
}
if (-not $CerPath) {
  $hit = Get-ChildItem $here -Filter '*.cer' -ErrorAction SilentlyContinue | Select-Object -First 1
  if (-not $hit) { Write-Host "× 当前目录没有证书 .cer：$here" -ForegroundColor Red; exit 1 }
  $CerPath = $hit.FullName
}
Write-Host ("[1/4] 安装包：{0}" -f (Split-Path $MsixPath -Leaf))
Write-Host ("      证书  ：{0}" -f (Split-Path $CerPath -Leaf))

# ---- 1) 信任证书（幂等：已存在则跳过）----
$certObj = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($CerPath)
$tp = $certObj.Thumbprint
$already = Get-ChildItem Cert:\LocalMachine\TrustedPeople -ErrorAction SilentlyContinue |
  Where-Object { $_.Thumbprint -eq $tp }
if ($already) {
  Write-Host ("[2/4] 证书已在「受信任人」中，跳过（{0}）" -f $tp)
}
else {
  Import-Certificate -FilePath $CerPath -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' | Out-Null
  Write-Host ("[2/4] 证书已装入「受信任人」（{0}）" -f $tp)
}

# ---- 2) 安装 MSIX ----
# 已装则先移除：MSIX 同版本重装会失败，升级要求更高版本；
# 这里用「先删再装」保证脚本可反复执行（幂等）。
$existing = Get-AppxPackage -Name 'ailinkfree.PengchuanTray' -ErrorAction SilentlyContinue
if ($existing) {
  Write-Host ("[3/4] 已安装 {0}，先移除旧版本…" -f $existing.Version)
  $existing | Remove-AppxPackage -ErrorAction Stop
}
Add-AppxPackage -Path $MsixPath -ErrorAction Stop
Write-Host '[3/4] MSIX 安装完成'

# ---- 3) 定位托盘 exe 并写 SendCommand ----
# 右键菜单的 COM 扩展运行在 dllhost.exe 里，它靠这个注册表值找到真正可运行的托盘 exe。
if (-not $TrayExe) {
  $candidates = @(
    (Join-Path $here 'PengchuanTray.exe'),
    (Join-Path $env:LOCALAPPDATA 'PengchuanTray\PengchuanTray.exe'),
    (Join-Path $env:ProgramFiles '贴传\PengchuanTray.exe'),
    (Join-Path ${env:ProgramFiles(x86)} '贴传\PengchuanTray.exe')
  ) | Where-Object { $_ -and (Test-Path $_) }
  if ($candidates.Count -gt 0) { $TrayExe = $candidates[0] }
}
if ($TrayExe -and (Test-Path $TrayExe)) {
  New-Item -Path 'HKCU:\Software\PengchuanTray' -Force | Out-Null
  Set-ItemProperty -Path 'HKCU:\Software\PengchuanTray' -Name 'SendCommand' -Value ('"' + $TrayExe + '"')
  Write-Host ("[4/4] SendCommand 已写入：{0}" -f $TrayExe)
}
else {
  Write-Host '[4/4] ⚠ 没找到托盘 exe，右键菜单点下去会找不到程序。' -ForegroundColor Yellow
  Write-Host '      请把 PengchuanTray.exe 放好后，用 -TrayExe 参数重跑本脚本，或用托盘菜单安装一次右键菜单。' -ForegroundColor Yellow
}

# ---- 4) 校验 ----
Write-Host ''
Write-Host '===== 安装结果校验 ====='
$pkg = Get-AppxPackage -Name 'ailinkfree.PengchuanTray' -ErrorAction SilentlyContinue
if (-not $pkg) { Write-Host '× 包未注册' -ForegroundColor Red; exit 1 }
Write-Host ("包      ：{0} {1}" -f $pkg.Name, $pkg.Version)
Write-Host ("签名类型：{0}   （None=开发者松散注册，只本机有效；Developer/Store=真签名安装）" -f $pkg.SignatureKind)
Write-Host ("状态    ：{0}" -f $pkg.Status)
$manifest = $pkg | Get-AppxPackageManifest
$cats = @()
foreach ($app in $manifest.Package.Applications.Application) {
  foreach ($ext in $app.Extensions.Extension) { $cats += $ext.Category }
}
Write-Host ("扩展    ：{0}" -f ($cats -join ', '))
$sc = (Get-ItemProperty 'HKCU:\Software\PengchuanTray' -ErrorAction SilentlyContinue).SendCommand
Write-Host ("SendCommand：{0}" -f $sc)
Write-Host ''
Write-Host '完成后请重启资源管理器（任务管理器里重启「Windows 资源管理器」），'
Write-Host '然后右键任意文件，主菜单应出现「用贴传发送到手机」。'
