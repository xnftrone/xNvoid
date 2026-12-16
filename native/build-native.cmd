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
if not defined VS if exist "C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\Tools\VsDevCmd.bat" (
    set "VS=C:\Program Files\Microsoft Visual Studio\2022\Community"
)
if not defined VS if exist "C:\Program Files\Microsoft Visual Studio\2022\BuildTools\Common7\Tools\VsDevCmd.bat" (
    set "VS=C:\Program Files\Microsoft Visual Studio\2022\BuildTools"
)
if not defined VS (
    echo [ERROR] MSVC BuildTools not found.
    exit /b 2
)

echo [1/3] Compiling xNvoid.Agent.x64.dll ...
cmd.exe /c ""%VS%\Common7\Tools\VsDevCmd.bat" -arch=x64 -host_arch=x64 >nul && cl /nologo /std:c++17 /EHsc /O2 /W3 /MT /utf-8 /LD native\Agent.cpp /Fo:build\Agent.x64.obj /Fe:build\xNvoid.Agent.x64.dll /link /IMPLIB:build\Agent.x64.lib" || exit /b 1

echo [2/3] Compiling xNvoid.Agent.x86.dll ...
cmd.exe /c ""%VS%\Common7\Tools\VsDevCmd.bat" -arch=x86 -host_arch=x64 >nul && cl /nologo /std:c++17 /EHsc /O2 /W3 /MT /utf-8 /LD native\Agent.cpp /Fo:build\Agent.x86.obj /Fe:build\xNvoid.Agent.x86.dll /link /IMPLIB:build\Agent.x86.lib" || exit /b 1

echo [3/3] Compiling xNvoid.Helper.x86.exe ...
cmd.exe /c ""%VS%\Common7\Tools\VsDevCmd.bat" -arch=x86 -host_arch=x64 >nul && cl /nologo /std:c++17 /EHsc /O2 /W3 /MT /utf-8 native\Helper32.cpp /Fo:build\Helper32.obj /Fe:build\xNvoid.Helper.x86.exe /link /SUBSYSTEM:WINDOWS" || exit /b 1

echo [OK] Native dual-arch stealth engine built successfully.
