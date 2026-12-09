@echo off
call "%~dp0..\..\build-installer.bat" %*
exit /b %ERRORLEVEL%
