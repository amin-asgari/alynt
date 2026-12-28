@echo off
setlocal
pushd "%~dp0"
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
if not defined VSROOT exit /b 1
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat" || exit /b 1
if not exist bin mkdir bin
cl /nologo /std:c++20 /utf-8 /permissive- /DUNICODE /D_UNICODE /DNDEBUG /DRESULT_DIAGNOSTICS_LEVEL=2 /Ivendor /O2 /EHsc /MT /LD /MP3 dllmain.cpp Activator.cpp MediaSource.cpp MediaStream.cpp FrameGenerator.cpp MFTools.cpp Tools.cpp WinTrace.cpp EnumNames.cpp /Fo:bin\ /Fe:bin\AlyntCameraSource.dll /link /DEF:VCamSampleSource.def mf.lib mfplat.lib mfuuid.lib mfsensorgroup.lib propsys.lib windowsapp.lib ole32.lib oleaut32.lib advapi32.lib strmiids.lib runtimeobject.lib user32.lib || exit /b 1
cl /nologo /std:c++20 /O2 /EHsc /MT /LD CameraHost.cpp /Fo:bin\CameraHost.obj /Fe:bin\AlyntCameraHost.dll /link mf.lib mfplat.lib mfuuid.lib mfsensorgroup.lib ole32.lib advapi32.lib || exit /b 1
exit /b 0
