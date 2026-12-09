@echo off
title Zonix - Ultra High-Speed Video Downloader Web Dashboard
color 0B
echo ---------------------------------------------------------
echo   ZONIX - Ultra High-Speed Video Downloader Web Server
echo ---------------------------------------------------------
echo Starting web server at http://localhost:50550 ...
cd /d "%~dp0\.."
dotnet run
if not "%1"=="--no-pause" pause
