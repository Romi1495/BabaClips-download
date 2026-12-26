@echo off
rem  .\install             build BabaClips and put it in the Start menu. Run it again to update. It closes BabaClips and opens it again
rem  .\install -Startup    the same, and start it with Windows from now on
rem  .\install -NoStartup  the same, and stop starting it with Windows
rem  .\install -Administrator and -NoAdministrator  the same, and run it as administrator from now on, or not
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
