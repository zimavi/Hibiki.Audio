# Release verification must use the same native package bytes consumers will receive.
param([Parameter(Mandatory)][string] $PackageDirectory)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
$directory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$reused = [Collections.Generic.List[string]]::new()

foreach ($component in @("FFmpeg", "Miniaudio", "Stretch", "Video")) {
    $id = "Hibiki.Audio.$component.Native"
    $version = (Get-Content -Raw (Join-Path $root "Hibiki.Audio.Native/$id/version.txt")).Trim()
    $file = "$id.$version.nupkg"
    $destination = Join-Path $directory $file
    if (!(Test-Path -LiteralPath $destination -PathType Leaf)) { throw "Missing freshly packed $file" }

    $lowerId = $id.ToLowerInvariant()
    $lowerVersion = $version.ToLowerInvariant()
    $url = "https://api.nuget.org/v3-flatcontainer/$lowerId/$lowerVersion/$lowerId.$lowerVersion.nupkg"
    $download = "$destination.download"
    try {
        $response = Invoke-WebRequest -Uri $url -OutFile $download -PassThru -SkipHttpErrorCheck
        switch ([int]$response.StatusCode) {
            200 {
                Move-Item -LiteralPath $download -Destination $destination -Force
                $reused.Add($file)
                Write-Host "Reusing published $file"
            }
            404 { Write-Host "New native package: $file" }
            default { throw "NuGet lookup for $file failed: HTTP $($response.StatusCode)" }
        }
    } finally {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
    }
}

# Publish only new native versions. This manifest travels with the tested artifacts.
[IO.File]::WriteAllLines((Join-Path $directory "reused-native-packages.txt"), $reused)
