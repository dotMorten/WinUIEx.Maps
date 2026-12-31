param(
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$env:Path += ";${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
$out = (Resolve-Path $OutputDirectory).Path
[xml]$feed = Get-Content "$out\MapSample.appinstaller" -Raw
$version = $feed.AppInstaller.Version
$bundleName = [IO.Path]::GetFileName(([uri]$feed.AppInstaller.MainBundle.Uri).AbsolutePath)
$project = "$PSScriptRoot\..\..\Samples\MapSample\MapSample.csproj"
$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\makeappx.exe" |
    Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (!$makeappx) { throw 'Install the Windows SDK to get MakeAppx.' }

$staging = New-Item -ItemType Directory -Path "$out\bundle" -Force
foreach ($arch in 'x64','arm64') {
    $platform = if ($arch -eq 'arm64') { 'ARM64' } else { 'x64' }
    dotnet publish $project -c Release -r "win-$arch" "-p:Platform=$platform" `
        "-p:MapSampleReleaseDir=$out" `
        -p:GenerateAppxPackageOnBuild=true -p:AppxPackageSigningEnabled=false -p:AppxBundle=Never `
        "-p:AppxPackageDir=$out\pkg\$arch\" -tl:off
    if ($LASTEXITCODE) { throw "Failed to publish $arch." }
    $packages = @(Get-ChildItem "$out\pkg\$arch" -Recurse -Filter '*.msix' |
        Where-Object FullName -NotMatch '\\Dependencies\\')
    if ($packages.Count -ne 1) { throw "Expected one $arch application package." }
    Copy-Item $packages[0].FullName "$staging\MapSample_$arch.msix"
}
& $makeappx.FullName bundle /d $staging.FullName /p "$out\$bundleName" /bv $version /o
if ($LASTEXITCODE) { throw 'Failed to create the MSIX bundle.' }
