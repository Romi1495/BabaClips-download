@echo off
rem  .\install             build BabaClips and put it in the Start menu. Run it again to update
rem  .\install -Startup    the same, and start it with Windows from now on
rem  .\install -NoStartup  the same, and stop starting it with Windows
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
