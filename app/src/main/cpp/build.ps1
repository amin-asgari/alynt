param([string]$Ndk = "$env:ANDROID_HOME\ndk\28.2.13676358")
$ErrorActionPreference = 'Stop'
$clang = "$Ndk\toolchains\llvm\prebuilt\windows-x86_64\bin\clang.exe"
Push-Location $PSScriptRoot
try {
    foreach ($abi in @('arm64-v8a','x86_64')) {
        $cpu = if ($abi -eq 'arm64-v8a') {'aarch64'} else {'x86_64'}
        New-Item -ItemType Directory -Force "../jniLibs/$abi" | Out-Null
        & $clang "--target=$cpu-linux-android31" -fPIC -shared -O3 -fvisibility=hidden -DFLOATING_POINT -DUSE_SMALLFT "-DEXPORT=" -Ispeexdsp/include echo.c speexdsp/libspeexdsp/mdf.c speexdsp/libspeexdsp/fftwrap.c speexdsp/libspeexdsp/smallft.c speexdsp/libspeexdsp/filterbank.c speexdsp/libspeexdsp/preprocess.c -lm "-Wl,-z,max-page-size=16384" "-Wl,--no-undefined" -o "../jniLibs/$abi/libalynt_echo.so"
        if ($LASTEXITCODE -ne 0) {throw "Native build failed for $abi"}
    }
} finally { Pop-Location }
