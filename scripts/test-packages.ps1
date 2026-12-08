# Consume the real NuGet artifacts outside the source tree, without project references.
param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][ValidateSet("win-x64", "linux-x64", "osx-arm64")][string] $Rid
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
$version = (Get-Content -Raw (Join-Path $root "version.txt")).Trim()
$expected = @{
    "Hibiki.Audio" = $version
    "Hibiki.Audio.Full" = $version
    "Hibiki.Audio.Miniaudio" = $version
    "Hibiki.Audio.FFmpeg" = $version
    "Hibiki.Audio.Stretch" = $version
    "Hibiki.Audio.Miniaudio.Native" = (Get-Content -Raw (Join-Path $root "Hibiki.Audio.Native/Hibiki.Audio.Miniaudio.Native/version.txt")).Trim()
    "Hibiki.Audio.FFmpeg.Native" = (Get-Content -Raw (Join-Path $root "Hibiki.Audio.Native/Hibiki.Audio.FFmpeg.Native/version.txt")).Trim()
    "Hibiki.Audio.Stretch.Native" = (Get-Content -Raw (Join-Path $root "Hibiki.Audio.Native/Hibiki.Audio.Stretch.Native/version.txt")).Trim()
}

foreach ($id in $expected.Keys) {
    $package = Join-Path $feed "$id.$($expected[$id]).nupkg"
    if (!(Test-Path -LiteralPath $package -PathType Leaf)) {
        throw "Missing package: $package"
    }
}

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE): $args" }
}

# A fresh project and NuGet cache, isolated from the checkout and each other.
$temp = [IO.Path]::GetTempPath()
# macOS exposes the temporary directory through /var, a symlink to /private/var.
# Use the physical path throughout so MSBuild item discovery and output paths agree.
if ($IsMacOS) {
    Push-Location -LiteralPath $temp
    try {
        $temp = & /bin/pwd -P
        if ($LASTEXITCODE -ne 0 -or !$temp) { throw "Could not resolve the macOS temporary directory" }
    } finally {
        Pop-Location
    }
}
$work = Join-Path $temp "hibiki-package-test-$([Guid]::NewGuid())"
$consumer = Join-Path $work "consumer"
New-Item -ItemType Directory -Path $consumer | Out-Null
Write-Host "Package consumer: $work"
$project = Join-Path $consumer "Consumer.csproj"
$config = Join-Path $work "NuGet.Config"
$cache = Join-Path $work "packages"

# The assembly name intentionally matches the smoke test so it can use the internal null audio device.
# It is built from the same test source but only references the Full NuGet package.
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AssemblyName>Hibiki.Audio.AotTest</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <EnableDefaultNoneItems>false</EnableDefaultNoneItems>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Hibiki.Audio.Full" Version="[$version]" />
    <None Include="Fixtures/tone*" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project -Encoding utf8

# Hibiki packages must resolve from this run's artifacts. NuGet.org supplies toolchain dependencies.
$escapedFeed = [Security.SecurityElement]::Escape($feed)
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="hibiki-artifacts" value="$escapedFeed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="hibiki-artifacts"><package pattern="Hibiki.Audio*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config -Encoding utf8

Copy-Item -LiteralPath (Join-Path $root "Hibiki.Audio.AotTest/Program.cs") -Destination $consumer
$fixtures = Join-Path $consumer "Fixtures"
New-Item -ItemType Directory -Path $fixtures | Out-Null
$fixtureFiles = @(Get-ChildItem -LiteralPath (Join-Path $root "Hibiki.Audio.IntegrationTests/Fixtures") -Filter "tone*" -File)
if ($fixtureFiles.Count -eq 0 -or "tone.flac" -notin $fixtureFiles.Name) {
    throw "Required source fixtures not found"
}
foreach ($fixture in $fixtureFiles) {
    Copy-Item -LiteralPath $fixture.FullName -Destination $fixtures
}

function Check-PackageGraph {
    $assets = Get-Content -Raw (Join-Path $consumer "obj/project.assets.json") | ConvertFrom-Json -AsHashtable
    foreach ($id in $expected.Keys) {
        $key = "$id/$($expected[$id])"
        if ($assets.libraries[$key].type -ne "package") {
            throw "Expected package dependency $key in the restored graph"
        }
    }
    if ($assets.libraries.Values.type -contains "project") {
        throw "Consumer unexpectedly restored a project reference"
    }
}

# No explicit RID: standard .NET probing and the per-RID subfolders in the output.
Invoke-DotNet restore $project --disable-build-servers --configfile $config --packages $cache
Check-PackageGraph
Invoke-DotNet run --project $project --disable-build-servers -c Release --no-restore -- --jit

# RID-specific publish: NativeAOT and the SDK's flattened native asset layout.
Invoke-DotNet restore $project --disable-build-servers -r $Rid '-p:PublishAot=true' --configfile $config --packages $cache
Check-PackageGraph
$publish = Join-Path $work "publish-aot"
Invoke-DotNet publish $project --disable-build-servers -c Release -r $Rid '-p:PublishAot=true' --no-restore -o $publish
$executable = Join-Path $publish "Hibiki.Audio.AotTest"
if ($IsWindows) { $executable += ".exe" }
& $executable
if ($LASTEXITCODE -ne 0) { throw "Packaged NativeAOT smoke test failed ($LASTEXITCODE)" }

Write-Host "Package consumer passed (JIT and NativeAOT, $Rid)."
# Keep failed runs for inspection. Remove only the unique temporary directory created by this run.
$resolved = (Resolve-Path -LiteralPath $work).Path
$parent = (Resolve-Path -LiteralPath $temp).Path.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
if ((Split-Path $resolved) -ne $parent -or (Split-Path $resolved -Leaf) -notlike "hibiki-package-test-*") {
    throw "Refusing to remove unexpected package-test directory: $resolved"
}
try {
    Remove-Item -LiteralPath $resolved -Recurse -Force
} catch {
    # A just-exited compiler can still hold a file open on Windows. Cleanup is
    # best effort after all assertions passed; never hide an actual test failure.
    Write-Warning "Package tests passed, but temporary files could not be removed: $($_.Exception.Message)"
}
