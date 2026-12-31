# Releasing MapSample

Push a tag on the commit to distribute. This publishes the sample only, not the SDK or NuGet packages.

```powershell
git tag MapSample/v1.0.0
git push origin MapSample/v1.0.0
```

Use an increasing `MapSample/vX.Y.Z` version. The workflow maps it to MSIX version
`X.Y.Z.0`. Each component must fit in 16 bits. Do not move a published tag.

## One-time signing setup

1. Configure the GitHub `release` environment to allow protected `MapSample/v*` tags.
   Configure the Azure app's federated credential for
   `repo:dotMorten/WinUIEx.Maps:environment:release` with audience `api://AzureADTokenExchange`.
   Grant the identity the Artifact Signing Certificate Profile Signer role on the signing profile.
2. Use the existing `AZURE_CLIENT_ID` and `AZURE_TENANT_ID` secrets and the same
   `AZURE_ARTIFACT_SIGNING_ENDPOINT`, `AZURE_ARTIFACT_SIGNING_ACCOUNT` and
   `AZURE_ARTIFACT_SIGNING_CERTIFICATE_PROFILE` variables as the NuGet signing workflow.
3. Set `MSIX_PUBLISHER` to the **exact certificate subject** of that public-trust profile.
   Keep the publisher and production package name stable across releases. Windows uses both
   to identify upgrades. No signing key or Azure Maps account key is packaged.

## Distribution

The [workflow](../../.github/workflows/release_mapsample.yml) builds self-contained
x64 and ARM64 packages, bundles them, signs and timestamps the bundle, and verifies
the signature and each embedded `Update.appinstaller`. It leaves the checked-in
development manifest and its local settings identity unchanged.

Each versioned release has a signed `MapSample_X.Y.Z.msixbundle` and `MapSample.appinstaller`.
The installer points to that specific bundle. Its update address is the
[stable feed](https://github.com/dotMorten/WinUIEx.Maps/releases/download/mapsample-updates/MapSample.appinstaller),
not GitHub's SDK-wide `releases/latest`. The workflow creates the `mapsample-updates`
feed release on first use and replaces only its installer asset on later releases.
Keep this release mutable. It is marked as a prerelease to keep it out of GitHub's
latest-release selection; it serves the same stable installer as the versioned release.

On Windows versions supporting embedded App Installer settings, installing the bundle
directly also registers updates. Prefer the `.appinstaller` download. Notification
checks run only for installed packages with a registered feed. The sample does not
install updates itself.

## Validate packaging locally

With the Windows SDK and Native AOT C++ tools installed, run from the repository root:

```powershell
$out = Join-Path $PWD 'artifacts\MapSampleLocal'
.\.github\scripts\New-MapSampleInstaller.ps1 -Tag MapSample/v1.0.0 -Publisher 'CN=Local Test' -OutputDirectory $out
.\.github\scripts\Build-MapSampleBundle.ps1 -OutputDirectory $out
.\.github\scripts\Test-MapSampleBundle.ps1 -OutputDirectory $out
```

Use a fresh output directory per version. This builds an unsigned test bundle without
registering a package, trusting a certificate or publishing a release.
