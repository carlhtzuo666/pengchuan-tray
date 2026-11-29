@echo off
rem Start the tray WATCHDOG through the Microsoft-signed dotnet host.
rem
rem IMPORTANT (2026-11-16, learned the hard way):
rem   * Do NOT rely on this script for an ELEVATED scheduled task.
rem     `cmd.exe` + `start` was observed to drop the child to LOW integrity
rem     even when the task RunLevel is HighestAvailable. With LOW integrity
rem     mouse injection is silently blocked by the EDR: SetCursorPos returns
rem     False with err=0 and SendInput returns 1 but does nothing, so the
rem     trackpad looks completely dead.
rem     -> The scheduled task now calls dotnet.exe directly (no cmd).
rem
rem   * Keep this file pure ASCII: cmd.exe parses .cmd with the OEM codepage
rem     (GBK on Chinese Windows) and UTF-8 Chinese text would be executed.
rem
rem This wrapper is kept for MANUAL launch / troubleshooting only.
cd /d "%~dp0"

set "TRAY_DLL=D:\tools\harness-personal\pengchuan-tray\bin\Release\net10.0-windows10.0.19041.0\win-x64\PengchuanTray.dll"
set "WATCHDOG_DIR=D:\tools\harness-personal\pengchuan-tray\watchdog\bin\Release\net10.0-windows\win-x64"

rem Resolve dotnet host: machine-wide install first, then PATH.
rem Never hardcode a dev-machine path (D:\dotnet-sdk) - absent on other machines.
set "DOTNET=C:\Program Files\dotnet\dotnet.exe"
if not exist "%DOTNET%" set "DOTNET="
if not defined DOTNET for /f "delims=" %%i in ('where dotnet 2^>nul') do set "DOTNET=%%i"
if not defined DOTNET (
  echo dotnet not found. Please install .NET Desktop Runtime first.
  exit /b 1
)
if not exist "%TRAY_DLL%" (
  echo tray dll not found: %TRAY_DLL%
  exit /b 1
)
if not exist "%WATCHDOG_DIR%\PengchuanWatchdog.dll" (
  echo watchdog dll not found in: %WATCHDOG_DIR%
  exit /b 1
)

start "" "%DOTNET%" "%WATCHDOG_DIR%\PengchuanWatchdog.dll" --target "%TRAY_DLL%" --host "%DOTNET%"
exit /b 0
