# 贴传 · MSIX 分发打包脚本（在开发机上跑）
#
# 作用：把已签名的 MSIX、签名证书（公钥 .cer）与目标机安装脚本打成**一个可直接拷走的目录**，
#       拷贝到另一台电脑后以管理员运行 install-on-target.ps1 即可完成安装。
#
# 为什么需要 .cer：MSIX 用自签名证书签名时，Windows 只信任「受信任人」里的证书。
#   目标机必须先把该证书的公钥装进 LocalMachine\TrustedPeople，否则 Add-AppxPackage
#   会报 0x800B0109（证书链不被信任）。.cer 只含公钥，**不含私钥**，可安全分发。
#
# 用法：
#   pwsh -File D:\tools\harness-personal\pengchuan-tray\scripts\pack-dist.ps1

[CmdletBinding()]
param(
  # 要分发的 MSIX（默认取 Package\output 下版本号最大的那个）
  [string]$MsixPath = '',
  # 签名证书指纹（默认本机开发证书）
  [string]$Thumbprint = 'CA73166DE5F2D65918E2463E7762A90C5A49AF85',
  # 输出目录（默认 dist\<版本>）
  [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

# ---- 选 MSIX ----
if (-not $MsixPath) {
  $outRoot = Join-Path $repo 'Package\output'
  $latest = Get-ChildItem $outRoot -Filter 'PengchuanTray-*-x64.msix' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
  if (-not $latest) { throw "没有找到 MSIX，请先运行 build-msix.ps1。目录：$outRoot" }
  $MsixPath = $latest.FullName
}
if (-not (Test-Path $MsixPath)) { throw "MSIX 不存在：$MsixPath" }
$msixItem = Get-Item $MsixPath
Write-Host ("MSIX: {0}  {1:N2} MB" -f $msixItem.Name, ($msixItem.Length / 1MB))

# ---- 版本：从文件名取（PengchuanTray-0.2.12-x64.msix → 0.2.12）----
$verMatch = [regex]::Match($msixItem.Name, 'PengchuanTray-([0-9.]+)-x64\.msix')
$ver = if ($verMatch.Success) { $verMatch.Groups[1].Value } else { 'unknown' }
if (-not $OutDir) { $OutDir = Join-Path $repo ("dist\" + $ver) }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Write-Host "输出目录: $OutDir"

# ---- 导出证书公钥（仅公钥，可安全分发）----
# 用 X509Store 而不是 Cert: 盘符：当本脚本被 PowerShell 7 作为子进程调起时，
# 继承的 PSModulePath 可能让 Microsoft.PowerShell.Security 加载失败，Cert: 盘会直接不存在。
$store = New-Object System.Security.Cryptography.X509Certificates.X509Store(
  [System.Security.Cryptography.X509Certificates.StoreName]::My,
  [System.Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser)
try {
  $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
  $cert = $store.Certificates | Where-Object { $_.Thumbprint -eq $Thumbprint } | Select-Object -First 1
} finally { $store.Close() }

if (-not $cert) { throw "当前用户证书库找不到指纹 $Thumbprint 的证书" }
$cerPath = Join-Path $OutDir 'PengchuanDev.cer'
[System.IO.File]::WriteAllBytes($cerPath, $cert.Export(
  [System.Security.Cryptography.X509Certificates.X509ContentType]::Cert))
Write-Host ("证书公钥已导出: {0}   Subject={1}" -f (Split-Path $cerPath -Leaf), $cert.Subject)

# ---- 复制 MSIX ----
Copy-Item $MsixPath (Join-Path $OutDir $msixItem.Name) -Force

# ---- 复制安装脚本 ----
Copy-Item (Join-Path $PSScriptRoot 'install-on-target.ps1') (Join-Path $OutDir 'install-on-target.ps1') -Force

# ---- 生成简要说明 ----
$readme = @"
贴传 Windows 端安装说明（v$ver）
================================

文件：
  $($msixItem.Name)        安装包（已签名）
  PengchuanDev.cer                 签名证书公钥
  install-on-target.ps1            一键安装脚本

安装步骤（需要管理员权限）：
  1. 右键「开始」→ 终端(管理员) / Windows PowerShell(管理员)
  2. 执行：
       cd "$OutDir"
       powershell -ExecutionPolicy Bypass -File .\install-on-target.ps1
  3. 安装完成后，右键任意文件即可看到「用贴传发送到手机」

前置条件：
  · Windows 10 2004 (19041) 或更高
  · 已安装 .NET 10 桌面运行时（微软官网可下载）
  · 托盘程序需在运行（安装脚本会尝试注册开机自启）

卸载：
  · 设置 → 应用 → 贴传 → 卸载
  · 或 powershell: Get-AppxPackage ailinkfree.PengchuanTray | Remove-AppxPackage
"@
[System.IO.File]::WriteAllText((Join-Path $OutDir '安装说明.txt'), $readme, (New-Object System.Text.UTF8Encoding($true)))

Write-Host ''
Write-Host "✅ 分发目录已就绪：$OutDir"
Get-ChildItem $OutDir | ForEach-Object { Write-Host ("   " + $_.Name) }
