@echo off
setlocal
cd /d "%~dp0.."
if not exist build mkdir build

set "VS="
if exist "%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" (
    for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
)
if not defined VS if exist "C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools\Common7\Tools\VsDevCmd.bat" (
    set "VS=C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools"
)
if not defined VS if exist "C:\Program Files\Microsoft Visual Studio\2022\BuildTools\Common7\Tools\VsDevCmd.bat" (
    set "VS=C:\Program Files\Microsoft Visual Studio\2022\BuildTools"
)

echo [Test Prep] Compiling real external Win32 Target64.exe and Target32.exe ...
cmd.exe /c ""%VS%\Common7\Tools\VsDevCmd.bat" -arch=x64 -host_arch=x64 >nul && cl /nologo /std:c++17 /EHsc /O2 /MT /utf-8 tests\TargetApp.cpp /Fo:build\Target64.obj /Fe:build\Target64.exe /link /SUBSYSTEM:WINDOWS" || exit /b 1
cmd.exe /c ""%VS%\Common7\Tools\VsDevCmd.bat" -arch=x86 -host_arch=x64 >nul && cl /nologo /std:c++17 /EHsc /O2 /MT /utf-8 tests\TargetApp.cpp /Fo:build\Target32.obj /Fe:build\Target32.exe /link /SUBSYSTEM:WINDOWS" || exit /b 1

if not defined NUGET_PACKAGES set "NUGET_PACKAGES=%USERPROFILE%\.nuget\packages"
if exist "build\.appdata\NuGet\NuGet.Config" set "APPDATA=%CD%\build\.appdata"

dotnet run --project tests\StudioCheck.csproj -c Release || exit /b 1
