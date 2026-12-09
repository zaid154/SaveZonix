@echo off
setlocal enabledelayedexpansion
title SaveZonix - 1-Click Build Setup EXE
color 0B
cd /d "%~dp0"

set "NO_PAUSE=0"
if /I "%~1"=="--no-pause" set "NO_PAUSE=1"

echo ========================================================
echo    SaveZonix - Building Production Setup Installer
echo ========================================================
echo Current Directory: %CD%

if exist "%~dp0SaveZonix-App\wwwroot\app.ico" (
    echo [0/4] Master Brand Assets already in sync. Skipping regeneration...
) else (
    echo [0/4] Synchronizing Master Brand Assets...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0branding\sync-branding.ps1"
    if !ERRORLEVEL! neq 0 (
        color 0C
        echo [ERROR] Brand sync failed!
        if "%NO_PAUSE%"=="0" pause
        exit /b !ERRORLEVEL!
    )
)

echo.
echo [1/4] Ensuring FFmpeg, FFprobe, and Extension ZIP package...
if not exist "%~dp0SaveZonix-App\ffmpeg.exe" (
    call "%~dp0SaveZonix-App\scripts\setup-ffmpeg.bat" --no-pause
    if !ERRORLEVEL! neq 0 (
        color 0C
        echo [ERROR] FFmpeg setup failed!
        if "%NO_PAUSE%"=="0" pause
        exit /b 1
    )
) else if not exist "%~dp0SaveZonix-App\ffprobe.exe" (
    call "%~dp0SaveZonix-App\scripts\setup-ffmpeg.bat" --no-pause
    if !ERRORLEVEL! neq 0 (
        color 0C
        echo [ERROR] FFprobe setup failed!
        if "%NO_PAUSE%"=="0" pause
        exit /b 1
    )
)

powershell -NoProfile -ExecutionPolicy Bypass -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; $extDir = Join-Path '%~dp0' 'SaveZonix-App\Extension'; $zipOut = Join-Path '%~dp0' 'SaveZonix-App\wwwroot\SaveZonix-Extension.zip'; $tmp = Join-Path $env:TEMP ('sz_ext_' + [guid]::NewGuid().ToString('N') + '.zip'); [System.IO.Compression.ZipFile]::CreateFromDirectory($extDir, $tmp, [System.IO.Compression.CompressionLevel]::Optimal, $false); Move-Item -Path $tmp -Destination $zipOut -Force"
if !ERRORLEVEL! neq 0 (
    color 0C
    echo [ERROR] Failed creating SaveZonix-Extension.zip!
    if "%NO_PAUSE%"=="0" pause
    exit /b 1
)

echo.
echo [2/4] Publishing C# App (win-x64, optimized)...
taskkill /F /IM SaveZonix-Setup* /T >nul 2>&1
taskkill /F /IM SaveZonixHost.exe /T >nul 2>&1
taskkill /F /IM Zonix.exe /T >nul 2>&1
taskkill /F /IM ISCC.exe /T >nul 2>&1

set "PUBLISH_DIR=%~dp0SaveZonix-App\bin\Release\net10.0\win-x64\publish"
if exist "%PUBLISH_DIR%" rmdir /s /q "%PUBLISH_DIR%" >nul 2>&1

dotnet publish "%~dp0SaveZonix-App\Zonix.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -o "%PUBLISH_DIR%"
if !ERRORLEVEL! neq 0 (
    color 0C
    echo.
    echo [ERROR] Dotnet publish failed!
    if "%NO_PAUSE%"=="0" pause
    exit /b !ERRORLEVEL!
)

echo.
echo [3/4] Publishing SaveZonix Native Host Launcher (isolated single-file win-x64)...
set "HOST_STAGE=%TEMP%\SaveZonixHost-Stage"
if exist "%HOST_STAGE%" rmdir /s /q "%HOST_STAGE%" >nul 2>&1
dotnet publish "%~dp0SaveZonixHost\SaveZonixHost.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o "%HOST_STAGE%"
if !ERRORLEVEL! neq 0 (
    color 0C
    echo.
    echo [ERROR] SaveZonixHost publish failed!
    if "%NO_PAUSE%"=="0" pause
    exit /b !ERRORLEVEL!
)
copy /y "%HOST_STAGE%\SaveZonixHost.exe" "%PUBLISH_DIR%\SaveZonixHost.exe" >nul
rmdir /s /q "%HOST_STAGE%" >nul 2>&1

for %%R in (Zonix.exe SaveZonixHost.exe ffmpeg.exe ffprobe.exe) do (
    if not exist "%PUBLISH_DIR%\%%R" (
        color 0C
        echo [ERROR] Required runtime binary missing from publish folder: %%R
        if "%NO_PAUSE%"=="0" pause
        exit /b 1
    )
)

echo.
echo [4/4] Compiling Setup EXE with Inno Setup...
del /f /q "%~dp0SaveZonix-App\installer\SaveZonix-Setup*.exe" >nul 2>&1

set "BUILD_DIR=%TEMP%\SaveZonix-Build"
if not exist "%BUILD_DIR%" mkdir "%BUILD_DIR%"
del /f /q "%BUILD_DIR%\SaveZonix-Setup*.exe" >nul 2>&1

set "ISCC="
for /f "delims=" %%I in ('where ISCC.exe 2^>nul') do if not defined ISCC set "ISCC=%%~fI"
if not defined ISCC if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC (
    for /f "tokens=2*" %%A in ('reg query "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1" /v InstallLocation 2^>nul') do (
        if exist "%%~B\ISCC.exe" set "ISCC=%%~B\ISCC.exe"
    )
)
if not defined ISCC (
    for /f "tokens=2*" %%A in ('reg query "HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1" /v InstallLocation 2^>nul') do (
        if exist "%%~B\ISCC.exe" set "ISCC=%%~B\ISCC.exe"
    )
)

if not defined ISCC (
    color 0C
    echo [ERROR] Inno Setup 6 ISCC.exe not found! Install Inno Setup 6 or add ISCC.exe to PATH.
    if "%NO_PAUSE%"=="0" pause
    exit /b 1
)

"%ISCC%" /O"%BUILD_DIR%" "%~dp0SaveZonix-App\installer\installer.iss"
if !ERRORLEVEL! neq 0 (
    color 0C
    echo.
    echo [ERROR] Inno Setup compilation failed!
    if "%NO_PAUSE%"=="0" pause
    exit /b !ERRORLEVEL!
)

echo.
set "FOUND_INSTALLER="
for %%F in ("%BUILD_DIR%\SaveZonix-Setup*.exe") do (
    set "FOUND_INSTALLER=%%~nxF"
    echo Placing finished installer into SaveZonix-App\installer...
    copy /y "%%F" "%~dp0SaveZonix-App\installer\%%~nxF" >nul
)

if defined FOUND_INSTALLER (
    echo.
    echo ========================================================
    echo   SUCCESS! Setup EXE is ready in:
    echo   SaveZonix-App\installer\%FOUND_INSTALLER%
    echo ========================================================
) else (
    echo [ERROR] Setup EXE not found in %BUILD_DIR%!
    if "%NO_PAUSE%"=="0" pause
    exit /b 1
)

echo.
if "%NO_PAUSE%"=="0" pause
exit /b 0
