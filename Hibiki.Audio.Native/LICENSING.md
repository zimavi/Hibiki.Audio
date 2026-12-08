# Native libraries and licensing

Hibiki Audio's own code is licensed under Apache-2.0 (LICENSE.txt and NOTICE).
The native NuGet packages also distribute the third-party components listed in
THIRD-PARTY-NOTICES.md. Those components retain their own license terms.

## FFmpeg

This software uses FFmpeg (https://ffmpeg.org/), licensed under LGPL-2.1-or-later.
Hibiki.Audio.FFmpeg.Native contains FFmpeg 9.0.3 (libavcodec, libavformat,
libavutil and libswresample), dynamically linked with Hibiki's Apache-2.0 C
wrapper. The build excludes GPL, nonfree and version3 code, disables network
support and enables only the curated audio components in scripts/build-ffmpeg.sh.
The script checks the resulting configuration and verifies the upstream source
archive's pinned SHA-256:

    ca9648b3add91f598ae8fecdddc18d8e58adc210efff22fd14a3ed39664aa7da

FFmpeg itself is unmodified. The native wrapper is separate source code.

### Corresponding source and rebuilding

The native package includes the exact upstream source archive at
source/ffmpeg-9.0.3.tar.xz, its LGPL license at licenses/FFmpeg/COPYING.LGPLv2.1,
the build script, the wrapper and its C smoke test, and the configure command
and compiler information for each of win-x64, linux-x64 and osx-arm64.
The same corresponding source and build records accompany native
binary releases on https://github.com/zimavi/Hibiki.Audio/releases.

For a GitHub release, download the FFmpeg Native build ZIP and the matching
versioned source tarball; extract the ZIP, then copy the tarball into the
source/ directory and restore its upstream name, ffmpeg-9.0.3.tar.xz.
The SHA256SUMS.txt manifest covers both files.

To rebuild from either distribution, extract its source/ directory to a writable
working directory, retaining its layout. In that directory, create a work
folder, place the bundled archive in its download/ subdirectory and run:

    mkdir -p ffmpeg-work/download
    cp ffmpeg-9.0.3.tar.xz ffmpeg-work/download/
    HIBIKI_FFMPEG_WORK="$PWD/ffmpeg-work" bash scripts/build-ffmpeg.sh

On Linux, the script builds linux-x64 and cross-compiles win-x64 with MinGW.
On an Apple Silicon Mac it builds osx-arm64, with macOS 15 as the minimum.
Pass a RID to build that target only. Requirements: make, curl, xz, and
on Linux gcc, nasm, pkg-config and mingw-w64 for Windows; on macOS the Xcode
command-line tools. The recorded per-RID configuration and compiler versions
help reproduce the original build; another compiler can produce different bytes.
Release Linux binaries target glibc 2.35 or newer.

### Replacing FFmpeg

FFmpeg is distributed as separate shared libraries, not compiled into the
managed assembly or native wrapper. Stop the application before replacing
them. Rebuild compatible shared libraries for the same platform and
architecture, preserving the Hibiki library names and the FFmpeg ABI major
versions used by the wrapper. Replace all matching FFmpeg libraries together
in the application's native asset directory (runtimes/<rid>/native for a
framework-dependent build without a specific RID; typically the application
directory for a RID-specific publish). Keep them together with the wrapper.
If changing the FFmpeg ABI, rebuild the wrapper against the new headers and
libraries as well. On platforms with signing requirements, an application
may need to be re-signed after a local replacement.

## miniaudio

Hibiki.Audio.Miniaudio.Native incorporates miniaudio 0.11.26 under MIT No
Attribution (MIT-0). Its exact license is included at
licenses/miniaudio/LICENSE.txt. Its vendored source and Hibiki's wrapper are
available in the repository under Hibiki.Audio.Native/third_party/miniaudio
and Hibiki.Audio.Native/shim. The native build scripts and CMake configuration
are in the same repository.

## Signalsmith Stretch

Hibiki.Audio.Stretch.Native incorporates Signalsmith Stretch and Signalsmith
Linear, both under the MIT license. Their license texts, which must accompany
copies of the library, are included at licenses/signalsmith-stretch/LICENSE.txt
and licenses/signalsmith-linear/LICENSE.txt. The vendored sources, with the exact
versions, and Hibiki's wrapper are available in the repository under
Hibiki.Audio.Native/third_party and Hibiki.Audio.Native/shim.

## Redistribution

When redistributing Hibiki's FFmpeg libraries, preserve the applicable
copyright and license notices and provide access to the exact corresponding
source and build instructions. Keep the libraries replaceable and do not
prohibit modification or reverse engineering for debugging those modifications
as permitted by the applicable LGPL terms. Keep the notices with redistributed
applications, not only in the development package cache. Consult the license
itself and FFmpeg's guidance for your distribution model:

- https://ffmpeg.org/legal.html
- https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

These notes explain Hibiki's distribution design; they are not legal advice.
