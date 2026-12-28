@echo off
setlocal
pushd "%~dp0"
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
if not defined VSROOT exit /b 1
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat" || exit /b 1
if not exist bin mkdir bin
cl /nologo /std:c++17 /O2 /EHsc /MT /LD Video.cpp /Fo:bin\Video.obj /Fe:bin\AlyntVideo.dll /link mfplat.lib mfuuid.lib wmcodecdspuuid.lib ole32.lib oleaut32.lib strmiids.lib
exit /b %errorlevel%
