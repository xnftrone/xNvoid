@echo off
setlocal
cd /d "%~dp0"
if not exist build mkdir build
powershell.exe -NoProfile -Command "Get-Process xNvoid -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep -Milliseconds 300"
if exist dist rd /s /q dist
mkdir dist

call native\build-native.cmd || exit /b 1
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File native\Icon.ps1 || exit /b 1

REM Ensure NuGet works cleanly even in restricted/offline environments where Roaming AppData is inaccessible
if not defined NUGET_PACKAGES set "NUGET_PACKAGES=%USERPROFILE%\.nuget\packages"
powershell.exe -NoProfile -Command "try { [IO.File]::OpenRead(\"$env:APPDATA\NuGet\NuGet.Config\").Dispose(); exit 0 } catch { exit 1 }"
if errorlevel 1 (
    if not exist "build\.appdata\NuGet" mkdir "build\.appdata\NuGet"
    > "build\.appdata\NuGet\NuGet.Config" echo ^<?xml version="1.0" encoding="utf-8"?^>^<configuration^>^<packageSources^>^<clear /^>^<add key="local" value="%NUGET_PACKAGES%" /^>^</packageSources^>^</configuration^>
    set "APPDATA=%CD%\build\.appdata"
)

echo [4/4] Publishing true single-file dist\xNvoid.exe ...
dotnet publish src\xNvoid.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist || exit /b 1
del /q dist\*.pdb 2>nul

echo [SUCCESS] Single-entry executable ready at: dist\xNvoid.exe
