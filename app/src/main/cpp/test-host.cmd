@echo off
setlocal
pushd "%~dp0"
for /f "usebackq tokens=*" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSROOT=%%i"
if not defined VSROOT exit /b 1
call "%VSROOT%\VC\Auxiliary\Build\vcvars64.bat" || exit /b 1
if not exist ..\..\..\build\aec3\test mkdir ..\..\..\build\aec3\test
pushd ..\..\..\build\aec3\test
cl /nologo /std:c++20 /O2 /EHsc /DNDEBUG /DWIN32_LEAN_AND_MEAN /D_USE_MATH_DEFINES /DWEBRTC_WIN /DNOMINMAX /MP3 /MT @..\..\..\src\main\cpp\test-host.rsp /Fe:aec_test.exe /link ws2_32.lib winmm.lib advapi32.lib || exit /b 1
aec_test.exe
exit /b %errorlevel%
