param(
    [Parameter(Mandatory)][string]$Tag,
    [Parameter(Mandatory)][string]$Publisher,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$PublisherDisplayName = 'dotMorten'
)

$ErrorActionPreference = 'Stop'
if ($Tag -cnotmatch '^MapSample/v((?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2})\z') {
    throw 'Expected a tag like MapSample/v1.2.3 without leading zeros.'
}
$version = $Matches[1]
$identityVersion = [version]"$version.0"
if ($identityVersion.Major -gt 65535 -or $identityVersion.Minor -gt 65535 -or
    $identityVersion.Build -gt 65535 -or $version -eq '0.0.0') {
    throw 'MSIX requires a nonzero version with components no greater than 65535.'
}
if ([string]::IsNullOrWhiteSpace($Publisher)) { throw 'MSIX_PUBLISHER is required.' }

$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
[xml]$manifest = Get-Content "$PSScriptRoot\..\..\Samples\MapSample\Package.appxmanifest" -Raw
$package = $manifest.Package
$package.Identity.Name = 'dotMorten.WinUIEx.Maps.MapSample'
$package.Identity.Version = "$identityVersion"
$package.Identity.Publisher = $Publisher
$package.Properties.DisplayName = 'WinUIEx.Maps Samples'
$package.Properties.PublisherDisplayName = $PublisherDisplayName
$visuals = $package.Applications.Application.VisualElements
$visuals.SetAttribute('DisplayName', $package.Properties.DisplayName)
$visuals.SetAttribute('Description', $package.Properties.DisplayName)
[void]$package.RemoveChild($package.PhoneIdentity)

$namespace = 'http://schemas.microsoft.com/appx/manifest/uap/windows10/13'
$package.SetAttribute('xmlns:uap13', $namespace)
$package.SetAttribute('IgnorableNamespaces', "$($package.IgnorableNamespaces) uap13")
$update = $manifest.CreateElement('uap13', 'AutoUpdate', $namespace)
$reference = $manifest.CreateElement('uap13', 'AppInstaller', $namespace)
$reference.SetAttribute('File', 'Update.appinstaller')
[void]$update.AppendChild($reference)
[void]$package.Properties.AppendChild($update)
$manifest.Save("$output\Package.appxmanifest")

$downloads = 'https://github.com/dotMorten/WinUIEx.Maps/releases/download'
$encodedTag = [uri]::EscapeDataString($Tag)
[xml]$feed = @"
<AppInstaller xmlns="http://schemas.microsoft.com/appx/appinstaller/2021"
    Version="$identityVersion" Uri="$downloads/mapsample-updates/MapSample.appinstaller">
  <MainBundle Name="$($package.Identity.Name)" Version="$identityVersion"
      Uri="$downloads/$encodedTag/MapSample_$version.msixbundle" />
  <UpdateSettings>
    <OnLaunch HoursBetweenUpdateChecks="0" ShowPrompt="false" UpdateBlocksActivation="false" />
    <AutomaticBackgroundTask />
  </UpdateSettings>
</AppInstaller>
"@
$feed.AppInstaller.MainBundle.SetAttribute('Publisher', $Publisher)
$feed.Save("$output\MapSample.appinstaller")
