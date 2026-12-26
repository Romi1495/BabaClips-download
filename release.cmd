@echo off
rem  .\release 1.0    make the two zips for friends in the release folder. Nothing goes online
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0release.ps1" %*
