[CmdletBinding()]
param(
    [string]$Dotnet = 'dotnet',
    [string]$Output = '',
    [string]$CablePack = '',
    [switch]$UseExistingMsi
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$desktop = "$root\windows\Alynt.Desktop"
$version = ([xml](Get-Content "$desktop\Alynt.Desktop.csproj" -Raw)).Project.PropertyGroup.Version
if (!$Output) { $Output = "$root\outputs\setup-$version" }
$Output = [IO.Path]::GetFullPath($Output)
if (!$CablePack) { $CablePack = "$root\windows\third-party\VB-CABLE\VBCABLE_Driver_Pack46.zip" }
if (!(Test-Path -LiteralPath $CablePack)) {
    throw 'Provide the original VB-Audio Pack 46 ZIP with -CablePack. See README.md.'
}
if ((Get-FileHash -LiteralPath $CablePack).Hash -ne 'BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90') {
    throw 'Unexpected VB-CABLE package. Review the vendor build before changing its pinned hash.'
}
New-Item -ItemType Directory -Force -Path $Output | Out-Null
if (!$UseExistingMsi) {
    $stage = Join-Path $Output ('stage-' + [Guid]::NewGuid().ToString('N'))
    & $Dotnet publish "$desktop\Alynt.Desktop.csproj" -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false -p:PublishTrimmed=false -o $stage
    if ($LASTEXITCODE) { throw 'Desktop publish failed.' }
    if (!(Test-Path "$stage\Assets\Alynt.ico")) { throw 'Missing window icon.' }
    & $Dotnet build "$root\windows\Alynt.Installer\Alynt.Package.wixproj" -t:Rebuild -c Release "-p:AlyntVersion=$version" -p:InstallerPlatform=x64 "-p:CameraDll=$root\windows\Camera\bin\AlyntCameraSource.dll" "-p:PublishDir=$stage" "-p:OutputPath=$Output\msi"
    if ($LASTEXITCODE) { throw 'WiX packaging failed.' }
}
$msi = "$Output\msi\Alynt-$version-x64.msi"
$hash = (Get-FileHash -LiteralPath $msi).Hash
$wi = New-Object -ComObject WindowsInstaller.Installer
$db = $wi.OpenDatabase($msi,0)
function Read-AlyntProperty([string]$name) {
    $q = $db.OpenView("SELECT Value FROM Property WHERE Property='$name'")
    [void]$q.Execute()
    return $q.Fetch().StringData(1).Trim()
}
$product = [string](Read-AlyntProperty 'ProductCode')
if ($product -notmatch '^\{[a-fA-F0-9-]{36}\}$') { throw 'Unexpected MSI product code.' }
if ((Read-AlyntProperty 'ProductVersion') -ne $version) { throw 'Version mismatch.' }
$query = $db.OpenView('SELECT FileName FROM File')
[void]$query.Execute()
$names = while ($row = $query.Fetch()) { ($row.StringData(1) -split '\|')[-1] }
if ($names -match '\.pdb$') { throw 'Debug symbols found in installer.' }
foreach ($required in 'Alynt.Desktop.exe','Alynt.ico','AlyntCameraSource.dll','AlyntCameraHost.dll','AlyntVideo.dll','Microsoft.UI.Xaml.dll') {
    if ($names -notcontains $required) { throw "Missing $required in the MSI." }
}
"internal static class Build { public const string Hash = ""$hash"", Product = ""$product"", Version = ""$version""; }" | Set-Content "$Output\Build.cs" -Encoding ASCII
$fx = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$refs = foreach ($name in 'mscorlib','System','System.Core','System.Xml','System.Drawing','System.Windows.Forms','System.Xaml','System.IO.Compression','System.IO.Compression.FileSystem','WPF\WindowsBase','WPF\PresentationFramework','WPF\PresentationCore') { "/reference:$fx\$name.dll" }
$sdk = (& $Dotnet --list-sdks | Where-Object { $_ -match '^10\.' } | Select-Object -Last 1)
if ($sdk -notmatch '^(\S+) \[(.+)\]') { throw 'Install the .NET 10 SDK.' }
$csc = "$($Matches[2])\$($Matches[1])\Roslyn\bincore\csc.dll"
$exe = "$Output\Alynt-Setup-$version-x64.exe"
& $Dotnet exec $csc /noconfig /nostdlib+ /nologo /target:winexe /platform:x64 /optimize+ /deterministic+ $refs "/out:$exe" "/win32icon:$desktop\Assets\Alynt.ico" "/resource:$PSScriptRoot\Setup.xaml,Setup.xaml" "/resource:$msi,Alynt.msi" "/resource:$CablePack,Cable.zip" "$Output\Build.cs" "$PSScriptRoot\Setup.cs"
if ($LASTEXITCODE) { throw 'Setup build failed.' }
& $exe --verify "$Output\Setup-preview.png" | Out-Host
if ($LASTEXITCODE) { throw 'Setup self-check failed.' }
Get-FileHash $exe
