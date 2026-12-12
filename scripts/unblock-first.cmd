@echo off
chcp 936 >nul
title 贴传助手 - 解除网络锁定
echo.
echo 正在解除本目录所有文件的「网络标记」...
echo.
powershell -NoProfile -ExecutionPolicy Bypass -Command "Get-ChildItem -LiteralPath '%~dp0' -Recurse -File | Unblock-File"
echo.
echo 完成。现在双击 PengchuanTray.exe 即可运行，不会再被 SmartScreen 阻止。
echo.
pause