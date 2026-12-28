param([string]$Sdk = $env:ANDROID_HOME, [string[]]$Abis = @('arm64-v8a','x86_64'))
$ErrorActionPreference = 'Stop'
$tools = "$Sdk/cmake/3.22.1/bin"
$toolchain = "$Sdk/ndk/28.2.13676358/build/cmake/android.toolchain.cmake"
$env:PATH = "$tools;$env:PATH"
foreach ($abi in $Abis) {
    $out = "$PSScriptRoot/../../../build/aec3/$abi"
    & "$tools/cmake.exe" -G Ninja -S "$PSScriptRoot/aec3" -B $out "-DCMAKE_TOOLCHAIN_FILE=$toolchain" "-DANDROID_ABI=$abi" -DANDROID_PLATFORM=android-31 -DANDROID_STL=c++_static -DCMAKE_BUILD_TYPE=Release
    if ($LASTEXITCODE) {throw "Configure failed $abi"}
    & "$tools/cmake.exe" --build $out -j 4
    if ($LASTEXITCODE) {throw "Build failed $abi"}
    & "$Sdk/ndk/28.2.13676358/toolchains/llvm/prebuilt/windows-x86_64/bin/llvm-strip.exe" --strip-unneeded "$out/libwebrtc_aec3.so"
    if ($LASTEXITCODE) {throw "Strip failed $abi"}
    New-Item -ItemType Directory -Force -Path "$PSScriptRoot/../jniLibs/$abi" | Out-Null
    Copy-Item "$out/libwebrtc_aec3.so" "$PSScriptRoot/../jniLibs/$abi/" -Force
}
