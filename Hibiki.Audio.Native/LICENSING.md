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

## FFmpeg and dav1d for video

Hibiki.Audio.Video.Native, which is optional, carries a second, separate build of the same FFmpeg 9.0.3 (libavcodec,
libavformat, libavutil and libswscale) under library names with the suffix -hbkv, so that it can be loaded beside the
audio build above, which it neither replaces nor changes. It is LGPL-2.1-or-later in the same way: no GPL, nonfree or
version3 components, network support disabled, and only the components listed in scripts/build-ffmpeg-video.sh
(demuxers for WebM/Matroska, MP4 and Ogg; decoders for VP8, VP9, Theora and AV1). The AV1 decoder is dav1d 1.5.5
(BSD-2-Clause, https://code.videolan.org/videolan/dav1d), built by the same script as a static library and linked into
libavcodec-hbkv; its licence is at licenses/dav1d/COPYING.dav1d in the package. Hardware decoding uses the system's own
Direct3D 11 (Windows) and VideoToolbox (macOS) through FFmpeg's LGPL code, loaded at run time or already part of the
system; nothing is added to the package for it. The script checks both upstream source
archives against pinned SHA-256 values:

    FFmpeg 9.0.3   ca9648b3add91f598ae8fecdddc18d8e58adc210efff22fd14a3ed39664aa7da
    dav1d 1.5.5    ca96b1d0ba3f01f55de7231d775892b64994ba061aaeeaaa4f662a390b3abf9e

The package includes both archives (source/ffmpeg-9.0.3.tar.xz, source/dav1d-1.5.5.tar.xz), the LGPL text, the build
script, the wrapper (hibiki_video) with its tests and test clips, and the configure command and compiler versions for
each of win-x64, linux-x64 and osx-arm64. To rebuild, proceed as for the audio build above with
scripts/build-ffmpeg-video.sh; it also needs meson and ninja. Replacing the libraries works as described for the audio
build, with the -hbkv names and ABI major versions (avcodec 63, avformat 63, avutil 61, swscale 10), and the dav1d
inside libavcodec-hbkv can be changed only by rebuilding that library.

On Linux and Windows the package also carries four small wrappers (hibiki_video_av60 to av63, Apache-2.0, built from the same
hibiki_video.c with HBK_VD_EXTERNAL against the headers of FFmpeg 6.1, 7.0, 8.0 and 9.0) that load the FFmpeg libraries a
user already has, for H.264 and HEVC. They contain no FFmpeg code beyond what the LGPL headers inline, and no FFmpeg
library is packaged for them; the FFmpeg each is tested with is built by scripts/build-video-external.sh, kept out of
every package, and its decoders are not distributed. What a user's own build is licensed under is between them and
its distributor.

The codecs were chosen because their licensors offer them royalty-free (VP8, VP9, Theora, AV1); H.264, HEVC and other
codecs whose patent pools charge for distribution are left out. On Windows and macOS the wrapper can hand H.264 and HEVC
to the decoders the system itself has (Media Foundation, VideoToolbox); no such decoder is in the package, only FFmpeg's two bitstream filters
that rewrite their framing (h264_mp4toannexb, hevc_mp4toannexb). That is not a guarantee that no third party holds
patents that read on them, and it is for whoever distributes the libraries to judge.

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

When redistributing Hibiki's FFmpeg libraries (the audio and the video build alike), preserve the applicable
copyright and license notices and provide access to the exact corresponding
source and build instructions. Keep the libraries replaceable and do not
prohibit modification or reverse engineering for debugging those modifications
as permitted by the applicable LGPL terms. Keep the notices with redistributed
applications, not only in the development package cache. Consult the license
itself and FFmpeg's guidance for your distribution model:

- https://ffmpeg.org/legal.html
- https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html

These notes explain Hibiki's distribution design; they are not legal advice.
