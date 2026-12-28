@echo off
setlocal
pushd "%~dp0"
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
if not defined VSROOT exit /b 1
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat" || exit /b 1
if not exist bin mkdir bin
cl /nologo /std:c++20 /O2 /EHsc /MT Probe.cpp /Fo:bin\Probe.obj /Fe:bin\CameraCheck.exe /link mf.lib mfplat.lib mfuuid.lib mfsensorgroup.lib ole32.lib advapi32.lib || exit /b 1
bin\CameraCheck.exe list
bin\CameraCheck.exe
exit /b %errorlevel%
