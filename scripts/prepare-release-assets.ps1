# Extract downloadable release assets from the already-validated NuGet packages.
param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = Split-Path $PSScriptRoot
$packages = (Resolve-Path -LiteralPath $PackageDirectory).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw "Release output directory must not already exist: $output"
}
New-Item -ItemType Directory -Path $output | Out-Null

function Copy-ArchiveEntries($source, $destination, [string[]] $names) {
    $archive = [IO.Compression.ZipFile]::Open($destination, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $names) {
            $entry = $source.GetEntry($name)
            if ($null -eq $entry) { throw "Missing release asset in package: $name" }
            $target = $archive.CreateEntry($name)
            # Fixed ZIP timestamp makes retries produce the same bytes for the same package.
            $target.LastWriteTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $inputStream = $entry.Open()
            $outputStream = $target.Open()
            try { $inputStream.CopyTo($outputStream) } finally {
                $outputStream.Dispose()
                $inputStream.Dispose()
            }
        }
    } finally { $archive.Dispose() }
}

foreach ($component in @("FFmpeg", "Miniaudio", "Stretch", "Video")) {
    $id = "Hibiki.Audio.$component.Native"
    $project = Join-Path $root "Hibiki.Audio.Native/$id"
    $version = (Get-Content -Raw (Join-Path $project "version.txt")).Trim()
    $package = [IO.Compression.ZipFile]::OpenRead((Join-Path $packages "$id.$version.nupkg"))
    try {
        $names = @($package.Entries.FullName)
        $common = @("LICENSE.txt", "NOTICE", "THIRD-PARTY-NOTICES.md", "LICENSING.md")
        $licenses = @($names | Where-Object { $_ -like "licenses/*" -and !$_.EndsWith("/") })
        if ($licenses.Count -eq 0) { throw "$id has no license files" }

        # One archive per component and RID, each with its notices.
        foreach ($rid in @("win-x64", "linux-x64", "osx-arm64")) {
            $native = @($names | Where-Object { $_ -like "runtimes/$rid/native/*" -and !$_.EndsWith("/") })
            if ($native.Count -eq 0) { throw "$id has no native libraries for $rid" }
            Copy-ArchiveEntries $package (Join-Path $output "$id.$version.$rid.zip") (@($common + $licenses + $native) | Sort-Object)
        }

        if ($component -eq "FFmpeg" -or $component -eq "Video") {
            # Keep the upstream archives byte-for-byte identical; the build archive keeps its rebuild layout.
            # The video package also carries dav1d's.
            $source = @($package.Entries | Where-Object { $_.FullName -like "source/ffmpeg-*.tar.xz" })
            if ($source.Count -ne 1) { throw "Expected one FFmpeg corresponding source archive" }
            if ($component -eq "Video") {
                $source += @($package.Entries | Where-Object { $_.FullName -like "source/dav1d-*.tar.xz" })
                if ($source.Count -ne 2) { throw "Expected one dav1d corresponding source archive" }
            }
            foreach ($archive in $source) {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($archive, (Join-Path $output "$id.$version.$($archive.Name)"))
            }
            $archives = @($source.FullName)
            $build = @($names | Where-Object { $_ -like "source/*" -and $archives -notcontains $_ -and !$_.EndsWith("/") })
            Copy-ArchiveEntries $package (Join-Path $output "$id.$version.build.zip") (@($common + $licenses + $build) | Sort-Object)
        }
    } finally { $package.Dispose() }
}

Get-ChildItem -LiteralPath $output -File | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
} | Set-Content -LiteralPath (Join-Path $output "SHA256SUMS.txt") -Encoding ascii
