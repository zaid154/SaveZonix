@echo off
echo ==========================================
echo  SaveZonix FFmpeg ^& FFprobe Auto-Setup
echo ==========================================
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup-ffmpeg.ps1"
if %ERRORLEVEL% neq 0 (
    echo [ERROR] FFmpeg setup failed!
    if not "%1"=="--no-pause" pause
    exit /b %ERRORLEVEL%
)
if not "%1"=="--no-pause" pause
exit /b 0
