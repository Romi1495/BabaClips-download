@echo off
if not exist "%~dp0install.ps1" (
  echo Extract the whole zip first: right-click it and choose Extract All. Then open Install in the new folder.
  pause
  exit /b 1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
pause
