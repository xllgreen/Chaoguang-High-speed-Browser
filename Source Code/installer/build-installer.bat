@echo off
setlocal enableextensions
rem Build the Chaoguang Browser setup.exe with Inno Setup (ISCC), v6 or v7.
rem This script is ASCII-only on purpose; the Chinese UI text lives in the .iss.
cd /d "%~dp0"

rem Locate ISCC.exe: machine-wide and per-user install dirs, both versions, then PATH.
set "ISCC="
set "PF86=%ProgramFiles(x86)%"
set "PF64=%ProgramFiles%"
set "LAD=%LOCALAPPDATA%\Programs"

if exist "%PF86%\Inno Setup 6\ISCC.exe" set "ISCC=%PF86%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%PF64%\Inno Setup 6\ISCC.exe" set "ISCC=%PF64%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%LAD%\Inno Setup 6\ISCC.exe" set "ISCC=%LAD%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%PF64%\Inno Setup 7\ISCC.exe" set "ISCC=%PF64%\Inno Setup 7\ISCC.exe"
if not defined ISCC if exist "%PF86%\Inno Setup 7\ISCC.exe" set "ISCC=%PF86%\Inno Setup 7\ISCC.exe"
if not defined ISCC if exist "%LAD%\Inno Setup 7\ISCC.exe" set "ISCC=%LAD%\Inno Setup 7\ISCC.exe"
if not defined ISCC for /f "delims=" %%I in ('where ISCC.exe 2^>nul') do if not defined ISCC set "ISCC=%%I"

if defined ISCC goto found

echo.
echo [ERROR] Inno Setup compiler ISCC.exe was not found.
echo Install Inno Setup 6 or 7 from https://jrsoftware.org/isdl.php
echo or add the Inno Setup folder to PATH, then run this again.
echo.
pause
exit /b 1

:found
echo Using compiler: "%ISCC%"
echo Compiling ChaoguangBrowser.iss ...
echo.
"%ISCC%" "ChaoguangBrowser.iss"
set "RC=%ERRORLEVEL%"

echo.
if not "%RC%"=="0" goto failed

echo [OK] Compile succeeded. Installer output folder:
echo      %~dp0..\bin\InstallerOutput\
dir /b "%~dp0..\bin\InstallerOutput\*.exe" 2>nul
echo.
pause
exit /b 0

:failed
echo [FAILED] ISCC exit code %RC%. Check the compiler messages above.
echo Common causes: publish folder missing - run dotnet publish first; or the output exe is in use.
echo.
pause
exit /b %RC%
