<#
.SYNOPSIS
    把语音模型上传到自有 CDN（share.ailinkfree.com/t/models/）。

.DESCRIPTION
    为什么要这个脚本：
      GitHub 在国内基本不可达，而国内镜像（hf-mirror）只有 2025-09-09「粤语增强」版，
      中英混说准确率明显劣于官方 2024-07-17 版（实测：function/async/unit
      被识别成「方UCTION/ASYNK/UNIQUE」）。因此产品主源必须是自有 CDN。

    需要上传两个文件到 CDN 的 /t/models/ 目录：
      1. sensevoice.tar.bz2   （官方 2024-07-17 整包，155 MB，解压后 228 MB）
      2. silero_vad.onnx      （1.7 MB）

    上传后托盘「语音输入 → 下载模型」会自动优先走自有 CDN，无需改代码。

.PARAMETER SourceDir
    本地存放上述两个文件的目录。默认 D:\PengchuanTray\models\_upload

.PARAMETER RemoteRoot
    CDN 上的目标前缀。默认 https://share.ailinkfree.com/t/models/

.NOTES
    传输本身依赖你环境里的工具（本机已确认存在 tcb，但没有 coscli/coscmd）。
    脚本按 coscli → coscmd → tcb 顺序尝试；都没有就只做本地准备并打印手工步骤。
    纯 ASCII 以外内容仅出现在注释，Windows PowerShell 5.1 下请用 -File 调用。
#>
[CmdletBinding()]
param(
    [string]$SourceDir = 'D:\PengchuanTray\models\_upload',
    [string]$RemoteRoot = 'https://share.ailinkfree.com/t/models/'
)

$ErrorActionPreference = 'Stop'

$bundle = Join-Path $SourceDir 'sensevoice.tar.bz2'
$vad = Join-Path $SourceDir 'silero_vad.onnx'

Write-Host "== 检查本地文件 =="
foreach ($f in @($bundle, $vad)) {
    if (Test-Path $f) {
        $mb = [math]::Round((Get-Item $f).Length / 1MB, 2)
        Write-Host ("  OK   {0}  {1} MB" -f (Split-Path $f -Leaf), $mb)
    } else {
        Write-Host ("  缺失 {0}" -f $f)
    }
}

$needBundle = -not (Test-Path $bundle)
if ($needBundle) {
    Write-Host ''
    Write-Host '== 需要先准备 sensevoice.tar.bz2 =='
    Write-Host '  两个途径：'
    Write-Host '    A) 你已经有的旧安装包解压出来的 models 目录：把 model.int8.onnx + tokens.txt 打进 tar.bz2'
    Write-Host '    B) 从官方地址下载（需能访问 GitHub）：'
    Write-Host '       https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17.tar.bz2'
}

Write-Host ''
Write-Host "== 上传目标：$RemoteRoot =="

function Find-Tool([string]$name) {
    $c = Get-Command $name -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    return $null
}

$coscli = Find-Tool 'coscli'
$coscmd = Find-Tool 'coscmd'
$tcb = Find-Tool 'tcb'

if ($coscli) {
    Write-Host "使用 coscli 上传（需已 coscli config init）"
    Write-Host "  coscli cp `"$bundle`" <bucket>/share/models/sensevoice.tar.bz2"
    Write-Host "  coscli cp `"$vad`"    <bucket>/share/models/silero_vad.onnx"
} elseif ($coscmd) {
    Write-Host "使用 coscmd 上传"
    Write-Host "  coscmd upload `"$bundle`" share/models/sensevoice.tar.bz2"
    Write-Host "  coscmd upload `"$vad`"    share/models/silero_vad.onnx"
} elseif ($tcb) {
    Write-Host "检测到 tcb（CloudBase CLI）："
    Write-Host "  tcb storage upload `"$bundle`" share/models/sensevoice.tar.bz2"
    Write-Host "  tcb storage upload `"$vad`"    share/models/silero_vad.onnx"
    Write-Host "  （若该版本的 tcb 没有 storage 子命令，请用 CloudBase 控制台上传）"
} else {
    Write-Host "未找到 coscli / coscmd / tcb。请用任一方式把两个文件放到 CDN 的 /t/models/ 下："
    Write-Host "  - 腾讯云 COS 控制台 → 目标桶 → 上传到 share/models/"
    Write-Host "  - 或安装 coscli 后重跑本脚本"
}

Write-Host ''
Write-Host '== 上传后的自检（在浏览器或浏览器地址栏验证）=='
Write-Host ("  {0}silero_vad.onnx      应直接下载 1.7 MB" -f $RemoteRoot)
Write-Host ("  {0}sensevoice.tar.bz2   应直接下载 155 MB（大文件首次可能回源较慢）" -f $RemoteRoot)
Write-Host ''
Write-Host '上传完成后，托盘菜单「语音输入 → 下载模型」会自动优先使用该 CDN。'
