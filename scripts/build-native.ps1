# Builds the native libraries with CMake, runs their tests and copies them to where the managed projects look:
# Hibiki.Audio.Native/Hibiki.Audio.{Miniaudio,Stretch}.Native/runtimes/<rid>/native (git-ignored). Windows;
# scripts/build-native.sh is the Linux and macOS counterpart.
param(
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$native = Join-Path $root 'Hibiki.Audio.Native'
$arm = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64'
$rid = if ($arm) { 'win-arm64' } else { 'win-x64' }
$build = Join-Path $native "build/$rid"

cmake -S $native -B $build -A $(if ($arm) { 'ARM64' } else { 'x64' })
if ($LASTEXITCODE -ne 0) { throw 'cmake configure failed' }
cmake --build $build --config $Configuration
if ($LASTEXITCODE -ne 0) { throw 'cmake build failed' }
ctest --test-dir $build -C $Configuration --output-on-failure
if ($LASTEXITCODE -ne 0) { throw 'native tests failed' }

foreach ($component in @(@('Miniaudio', 'hibiki_miniaudio.dll'), @('Stretch', 'hibiki_stretch.dll'))) {
    $name, $library = $component
    $target = Join-Path $native "Hibiki.Audio.$name.Native/runtimes/$rid/native"
    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item (Join-Path $build "out/$library") $target -Force
    Write-Host "Copied $library to $target"
}
