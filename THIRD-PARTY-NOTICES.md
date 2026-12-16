# Third-party notices

The native packages contain the following third-party components. Hibiki's own
code remains under Apache-2.0.

| Component | Version | License |
|---|---|---|
| FFmpeg (avutil, avcodec, avformat, swresample) | 9.0.3 | LGPL-2.1-or-later (no GPL, nonfree or version3 components) |
| FFmpeg, video build (avutil, avcodec, avformat, swscale) | 9.0.3 | LGPL-2.1-or-later (no GPL, nonfree or version3 components) |
| dav1d (inside the video build's avcodec) | 1.5.5 | BSD-2-Clause |
| miniaudio | 0.11.26 | MIT-0 (MIT No Attribution) |
| Signalsmith Stretch | 1.4.0 + 1 commit (88061fd) | MIT |
| Signalsmith Linear | 0.6.6 | MIT |

This software uses code from FFmpeg (https://ffmpeg.org/).
The corresponding unmodified source archive and build configuration are included
in Hibiki.Audio.FFmpeg.Native and are to accompany its GitHub releases. The video
build's FFmpeg and dav1d source archives and build configuration are included
in Hibiki.Audio.Video.Native in the same way.
Each native package includes the applicable license text in licenses/.
See Hibiki.Audio.Native/LICENSING.md in the repository (LICENSING.md in each
native package) for source, build and library replacement instructions.
