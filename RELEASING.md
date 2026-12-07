# Releasing Hibiki Audio

The release workflow publishes NuGet packages and GitHub release assets from the
same artifacts that passed the CI package-consumer tests. The first planned
version is 0.1.0-alpha.1. Until the first release succeeds, use source builds
or download the packages from a successful CI run.

## Package versions

The root version.txt is the version of Hibiki.Audio, Hibiki.Audio.FFmpeg,
Hibiki.Audio.Miniaudio and Hibiki.Audio.Full. The native package versions live
independently in these files:

- Hibiki.Audio.Native/Hibiki.Audio.FFmpeg.Native/version.txt
- Hibiki.Audio.Native/Hibiki.Audio.Miniaudio.Native/version.txt

Bump a native version if that component's native libraries, wrapper ABI,
build configuration or bundled redistribution material changes. Do not reuse
a version for different native artifacts. If the native version is already
published, release CI downloads that exact NuGet package and tests it with the
current managed packages instead of uploading a rebuild. Ordinary CI still
builds and tests the native source. Managed backend dependencies use the
native version from their project references.

## One-time setup

1. In [NuGet.org Trusted Publishing](https://www.nuget.org/account/trustedpublishing),
   create a policy for repository owner `zimavi`, repository `Hibiki.Audio`,
   workflow file `publish.yml`, with no environment restriction. Use the
   account or organisation that will own the packages.
2. In [GitHub Actions repository secrets](https://github.com/zimavi/Hibiki.Audio/settings/secrets/actions),
   configure `NUGET_USER` with the NuGet.org profile name, not the email address.
3. The tag-triggered publish job requests `id-token: write` for OIDC login and
   `contents: write` for the GitHub release. No long-lived NuGet API key is
   required.

See [NuGet Trusted Publishing documentation](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing).

## Dry run

Before tagging, run the **Publish Hibiki Audio** workflow manually from the
[Actions tab](https://github.com/zimavi/Hibiki.Audio/actions). Manual
dispatch only validates/builds/tests and prepares artifacts; it cannot
publish packages or create a GitHub release, even when run at a tag.

The workflow runs unit tests, native C smoke and managed integration tests,
NativeAOT tests, universal package validation and isolated JIT/NativeAOT
package-consumer tests on win-x64, linux-x64 and osx-arm64. Download the
`packages` and `release-assets` workflow artifacts to inspect the output.

For local package-consumer testing using a downloaded complete package feed:

```powershell
pwsh scripts/test-packages.ps1 -PackageDirectory artifacts/packages -Rid win-x64
```

Use the host RID on Linux (linux-x64) or Apple Silicon (osx-arm64). A .NET 10
SDK and the platform NativeAOT toolchain are required. Do not use local
diagnostic packages as release artifacts.

## Publish

1. Commit the intended release content and version files, then push and
   wait for green CI and a successful dry run.
2. Ensure the intended commit contains the matching root version.txt.
3. Create and push the corresponding tag. For the first release:

```bash
git tag v0.1.0-alpha.1
git push origin v0.1.0-alpha.1
```

The workflow rejects a mismatched tag. It publishes new native packages
first, followed by the core, managed backends and Full meta-package.
The managed code packages have portable PDB symbol packages and Source Link.
It creates a GitHub release only after the NuGet push step succeeds.
A version containing a prerelease suffix is marked as a GitHub prerelease.

Check the NuGet package pages and the [GitHub release](https://github.com/zimavi/Hibiki.Audio/releases)
after the workflow succeeds. NuGet indexing may take time.

## GitHub release assets

- Six ZIP archives: one for each native component and each supported RID.
  Each contains its applicable libraries, license texts and notices.
- FFmpeg's exact upstream source tarball, with the native package version in
  its asset filename.
- FFmpeg build ZIP with the build script, wrapper sources, test and per-RID
  configuration/compiler records.
- SHA256SUMS.txt for the eight archives.

For source rebuilding and library replacement, see
[Hibiki.Audio.Native/LICENSING.md](Hibiki.Audio.Native/LICENSING.md).

## Failed releases

Do not move a published tag or overwrite a release. The workflow refuses
to overwrite an existing GitHub release. If a failure occurs before the
release is created, inspect the failed job and rerun the workflow associated
with that original tag. Already-published native packages are reused; a
conflict during a new native upload fails so a fresh verification can reuse
the published bytes. Managed package pushes skip duplicates for retries.
NuGet and GitHub Releases are separate services, so publication is not atomic.

If published code needs a correction, increment the appropriate versions and
create a new release instead of replacing the old one.
