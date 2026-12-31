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

## Optional telemetry

Set the GitHub Actions variable `MAPSAMPLE_SENTRY_DSN` to the Sentry project's
public .NET client DSN before tagging a release. This value ships in the package.
Never use a handoff code, auth token, or private key. Without a DSN, the build omits
the Sentry dependency, reporting code, and setting. Local development builds omit
them even when the variable is set.

Installed releases with a DSN use the Windows geographic region and the
[AI Dev Gallery region list](https://github.com/microsoft/ai-dev-gallery/blob/main/AIDevGallery/Telemetry/PrivacyConsentHelpers.cs).
In listed regions or when the region is unavailable, the first launch asks for
permission before initializing telemetry. Otherwise it defaults to on. The region
is checked locally. **Home > Send telemetry** controls both crash reports and sample
views, and the choice persists across updates. Reports contain the package release, exception
types, and stack frame method and module names. They exclude exception messages,
file paths, breadcrumbs, and user content. Native crash dumps are disabled.

In Sentry Metrics, sum `mapsample.sample.views` grouped by `sample` and sort
descending to rank samples. Each successful navigation to a sample adds one view
using its built-in navigation tag. Home and reselecting the current sample do not
count. Returning to a sample counts again, so this measures views, not unique users.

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
