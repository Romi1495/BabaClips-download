@echo off
rem  .\site            see the website with your changes, before anyone else does
rem  .\site publish    put them on babaclips.com
setlocal
set "exe=%~dp0bin\Release\net10.0\BabaClips.exe"
if not exist "%exe%" (
  echo Build BabaClips first: dotnet build -c Release
  exit /b 1
)
set "action=%~1"
if "%action%"=="" set "action=preview"
rem Piping makes the window wait for BabaClips and show what it says.
"%exe%" site "%action%" "%~dp0cloud\site" | "%SystemRoot%\System32\find.exe" /v ""
