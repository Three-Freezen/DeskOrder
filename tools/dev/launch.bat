@echo off
rem Dev quick launch: double-click to build and run the Debug build.
rem After the repo tidy-up this file lives in tools\dev\, so go up two levels
rem to the repo root (where DesktopZones.csproj lives).
cd /d "%~dp0..\.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1"
