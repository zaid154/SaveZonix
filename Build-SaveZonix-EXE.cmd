@echo off
setlocal EnableExtensions

title SaveZonix - Build Desktop EXE Installer
cd /d "%~dp0"

set "NO_PAUSE=0"
if /I "%~1"=="--no-pause" set "NO_PAUSE=1"

echo ============================================================
echo   SaveZonix Desktop EXE Builder
echo   Project: %cd%
echo ============================================================
echo.

where node >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Node.js PATH par nahi mila. Pehle Node.js install karein.
    if "%NO_PAUSE%"=="0" pause
    exit /b 1
)

where npm >nul 2>&1
if errorlevel 1 (
    echo [ERROR] npm PATH par nahi mila. Node.js installation check karein.
    if "%NO_PAUSE%"=="0" pause
    exit /b 1
)

if not exist "scripts\build-exe.js" (
    echo [ERROR] scripts\build-exe.js nahi mili. Is file ko SaveZonix project root me rakhein.
    if "%NO_PAUSE%"=="0" pause
    exit /b 1
)

if not exist "node_modules" (
    if not exist "client\node_modules" (
        echo [INFO] Dependencies missing hain. "npm run install:all" chalaya ja raha hai...
        call npm run install:all
        if errorlevel 1 (
            echo.
            echo [FAILED] Dependencies install karne me error aaya.
            if "%NO_PAUSE%"=="0" pause
            exit /b 1
        )
    )
)

echo [STEP 1/2] Latest React frontend build aur Electron NSIS setup ban raha hai...
echo (Isme 1-2 minute lag sakte hain, kripya window band na karein)
echo.

call npm run build:exe
if errorlevel 1 (
    echo.
    echo ============================================================
    echo   [FAILED] EXE build fail ho gaya. Upar error details dekhein.
    echo ============================================================
    if "%NO_PAUSE%"=="0" pause
    exit /b 1
)

echo.
echo ============================================================
echo   [SUCCESS] Naya Installer Ready Hai!
echo   File: %~dp0downloads\SaveZonix-Setup.exe
echo ============================================================
echo.

if "%NO_PAUSE%"=="0" (
    if exist "%~dp0downloads\SaveZonix-Setup.exe" (
        explorer /select,"%~dp0downloads\SaveZonix-Setup.exe"
    )
    pause
)

exit /b 0
