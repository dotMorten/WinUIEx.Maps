$ErrorActionPreference = 'Stop'
$generate = "$PSScriptRoot\..\..\..\.github\scripts\New-MapSampleInstaller.ps1"
$destination = [IO.Directory]::CreateTempSubdirectory('MapSampleInstaller-')
try {
    $publisher = 'CN=Sample & Test, O=Publisher, C=US'
    $arguments = @{ Publisher = $publisher; OutputDirectory = $destination.FullName }
    foreach ($tag in 'v1.0.0','MapSample/v01.2.3','MapSample/v1.0.0-beta','MapSample/v1.2.65536','MapSample/v0.0.0') {
        $rejected = $false
        try { & $generate @arguments -Tag $tag } catch { $rejected = $true }
        if (!$rejected) { throw "Unexpectedly accepted $tag." }
    }

    [xml]$dev = Get-Content "$PSScriptRoot\..\Package.appxmanifest" -Raw
    if ($dev.Package.Properties.AutoUpdate -or
        $dev.Package.Properties.DisplayName -cne 'WinUIEx.Maps Samples - Dev' -or
        $dev.Package.Applications.Application.VisualElements.DisplayName -cne 'WinUIEx.Maps Samples - Dev') {
        throw 'Local builds must remain separate from the auto-update channel.'
    }
    foreach ($version in '1.2.3','1.2.4') {
        & $generate @arguments -Tag "MapSample/v$version"
        [xml]$manifest = Get-Content "$destination\Package.appxmanifest" -Raw
        [xml]$xml = Get-Content "$destination\MapSample.appinstaller" -Raw
        $installer = $xml.AppInstaller
        $package = $manifest.Package
        $base = 'https://github.com/dotMorten/WinUIEx.Maps/releases/download'
        if ($package.Identity.Name -eq $dev.Package.Identity.Name -or
            $package.Properties.DisplayName -cne 'WinUIEx.Maps Samples' -or
            $package.Applications.Application.VisualElements.DisplayName -cne 'WinUIEx.Maps Samples' -or
            $package.Properties.AutoUpdate.AppInstaller.File -cne 'Update.appinstaller' -or
            $package.Identity.Publisher -cne $publisher -or $package.Identity.Version -cne "$version.0" -or
            $installer.MainBundle.Name -cne $package.Identity.Name -or $installer.MainBundle.Publisher -cne $publisher -or
            $installer.MainBundle.Version -cne "$version.0" -or $installer.Version -cne "$version.0" -or
            $installer.Uri -cne "$base/mapsample-updates/MapSample.appinstaller" -or
            $installer.MainBundle.Uri -cne "$base/MapSample%2Fv$version/MapSample_$version.msixbundle" -or
            $installer.UpdateSettings.OnLaunch.HoursBetweenUpdateChecks -ne '0' -or
            $installer.UpdateSettings.OnLaunch.UpdateBlocksActivation -ne 'false' -or
            $null -eq $installer.UpdateSettings.AutomaticBackgroundTask) {
            throw "Invalid package identity or update settings for $version."
        }
    }
} finally {
    foreach ($file in 'Package.appxmanifest','MapSample.appinstaller') {
        [IO.File]::Delete((Join-Path $destination.FullName $file))
    }
    $destination.Delete()
}
