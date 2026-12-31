param(
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$out = (Resolve-Path $OutputDirectory).Path
$installer = Get-Content "$out\MapSample.appinstaller" -Raw
[xml]$feed = $installer
$expected = $feed.AppInstaller.MainBundle
$bundleName = [IO.Path]::GetFileName(([uri]$expected.Uri).AbsolutePath)

function Read-Entry($archive, $name) {
    $entry = $archive.GetEntry($name)
    if (!$entry) { throw "Missing $name in archive." }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Assert-Identity($identity) {
    foreach ($key in 'Name','Publisher','Version') {
        if ($identity.GetAttribute($key) -cne $expected.GetAttribute($key)) {
            throw "Package $key does not match MapSample.appinstaller."
        }
    }
}

$bundle = [IO.Compression.ZipFile]::OpenRead("$out\$bundleName")
try {
    [xml]$index = Read-Entry $bundle 'AppxMetadata/AppxBundleManifest.xml'
    Assert-Identity $index.Bundle.Identity
    $apps = @($index.Bundle.Packages.Package | Where-Object Type -eq 'application')
    if (($apps.Architecture | Sort-Object) -join ',' -cne 'arm64,x64') {
        throw 'Expected one x64 and one ARM64 application.'
    }
    foreach ($app in $apps) {
        $stream = $bundle.GetEntry($app.FileName).Open()
        try {
            $package = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
            try {
                [xml]$manifest = Read-Entry $package 'AppxManifest.xml'
                Assert-Identity $manifest.Package.Identity
                if ($manifest.Package.Identity.ProcessorArchitecture -cne $app.Architecture -or
                    $app.Version -cne $expected.Version) { throw 'Incorrect bundle entry.' }
                $reference = $manifest.Package.Properties.AutoUpdate.AppInstaller
                if ($reference.NamespaceURI -cne 'http://schemas.microsoft.com/appx/manifest/uap/windows10/13' -or
                    $reference.File -cne 'Update.appinstaller' -or
                    (Read-Entry $package 'Update.appinstaller') -cne $installer) {
                    throw "Missing or mismatched embedded feed in $($app.FileName)."
                }
            } finally { $package.Dispose() }
        } finally { $stream.Dispose() }
    }
} finally { $bundle.Dispose() }
