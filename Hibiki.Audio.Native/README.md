# Hibiki.Audio.Native

The C layer: small flat wrappers with an opaque-handle interface, so the managed code never touches a miniaudio or
FFmpeg struct. One shared library per job.

| Library | Source | Status |
|---|---|---|
| `hibiki_miniaudio` (output) | `shim/hibiki_miniaudio.{h,c}` over the vendored miniaudio in `third_party/miniaudio` | built, tested against the null device and a real device |
| `hibiki_stretch` (time stretching) | `shim/hibiki_stretch.{h,cpp}` over the vendored Signalsmith headers in `third_party` | used by `Hibiki.Audio.Stretch` |
| `hibiki_ffmpeg` (decoding) | `shim/hibiki_ffmpeg.{h,c}` over Hibiki's FFmpeg build (below) | used by `Hibiki.Audio.FFmpeg`; tested by its format tests |
| `hibiki_video` (video decoding, optional) | `shim/hibiki_video.{h,c}` over Hibiki's second, video-only FFmpeg build (see Video) | built and tested in C (`tests/video_smoke.c`); no managed project uses it yet |

## Build and test

```
cmake -S Hibiki.Audio.Native -B Hibiki.Audio.Native/build/<name>
cmake --build Hibiki.Audio.Native/build/<name> --config Release
ctest --test-dir Hibiki.Audio.Native/build/<name> -C Release --output-on-failure
```

Windows uses the installed Visual Studio (`-G "Visual Studio 18 2026" -A x64`, with a static C runtime, so no Visual C++
redistributable is needed). Linux uses gcc and g++. miniaudio needs nothing but libc: it loads PulseAudio and ALSA at run
time. The stretcher is C++, and its runtime is linked into the library where the static one is installed, as on the CI
machines that build releases; otherwise the library uses the system's `libstdc++`.
Everything built lands in `build/<name>/out`.

`ctest` uses miniaudio's null device. To also open the real default device and play silence on it, configure with
`-DHBK_HARDWARE_TESTS=ON`, or run `out/miniaudio_smoke --real` (it lists the devices too).

## FFmpeg

```
bash scripts/build-ffmpeg.sh              # on Linux: Linux and Windows
wsl bash scripts/build-ffmpeg.sh          # from Windows, in the repository folder
bash scripts/build-ffmpeg.sh osx-arm64    # on an Apple Silicon Mac
```

Builds FFmpeg 9.0.3 for linux-x64 and, cross-compiled with mingw-w64, win-x64, then the `hibiki_ffmpeg` wrapper with the
same compilers, and runs `tests/ffmpeg_smoke.c` (the Windows one only under WSL). Needs gcc, make, nasm, pkg-config,
curl, xz and mingw-w64. On Apple Silicon, the script builds osx-arm64 with the Xcode command-line tools and targets
macOS 15 or later. The source is downloaded from ffmpeg.org and checked against the SHA-256 in the script.

The wrapper converts to float32 at the rate and channel count asked for, with FFmpeg's default resampler and downmix
(peaks over full scale are left for the engine's limiter), except that mono goes to both sides of stereo at full level.
Damaged packets are skipped; 50 in a row, or an I/O error, is a failure. In WavPack the wrapper looks for the next block
itself, which FFmpeg does not.
Known and left as it is, so as not to patch FFmpeg: a cut-off Musepack (SV8) file plays nothing. `mpc8_handle_chunk` in
`libavformat/mpc8.c` returns without going back when the seek table, at the end of the file, cannot be read, which leaves
the reader past the end.

A seek opens the file again, starts decoding at least half a second early and drops what precedes the target, because
FFmpeg's own seek within a file already read gives wrong audio in some formats. WMA loses its first 2048 samples and raw
AAC (`.aac`) starts with the encoder's 1024 added ones, so their positions are shifted by that much against the source.
An MP3 without a Xing or VBRI header, raw AAC and Musepack are read through when opened, without decoding, to find
their length: FFmpeg guesses the first two from the bit rate and rounds Musepack down to packets of 1.7 s. Its seek
fails in Musepack too, so seeking there skips packets instead.
Opening can be stopped by a flag that another thread sets: FFmpeg's interrupt callback checks it before each read of a
file, the stream reader before each read of a stream.

A stream is read through two callbacks (`hbk_ff_stream`); a seek takes it back to where it began and opens it again, as
with a file. One that cannot seek gives its size as 0 (unknown), without which FFmpeg's MP3 reader leaves the encoder's
padding in, and fails to open if it yields no audio at all (MP4 with the index at the end, Musepack).
DSD is reported at its one-bit rate (2822400 Hz for DSD64) and played converted to PCM.

- Audio only: demuxers and decoders for WAV, AIFF, FLAC, MP3, AAC/M4A, ALAC, Ogg Vorbis, Opus, WMA, APE, WavPack,
  Musepack, TTA and DSD (the script lists them). No muxers, no encoders, no network; the only protocol is `file`.
- LGPL 2.1 or later: no GPL, nonfree or version3 parts. The script fails if the configuration says otherwise.
- Libraries are named `*-hibiki*`, so they cannot be mistaken for another FFmpeg in the same process. To use your own
  build of them, change the script and run it.
- The same source and compiler give the same bytes. Another compiler version gives different ones.
- The linux-x64 libraries need glibc 2.35 or newer (checked for a build on Ubuntu 24.04; releases are to be built on
  22.04).

## Native NuGet packages

Each native package carries all three supported RIDs under runtimes/<rid>/native.
Packing fails unless every required shared library exists. Regular source builds
can still use only the native files available locally. The FFmpeg build also
produces source/ under its packaging project with the verified source archive,
LGPL license and per-RID build records. The native packages include their
applicable license and notices; FFmpeg's package includes its corresponding source.
See [LICENSING.md](LICENSING.md).

## Choices

- Playback only. miniaudio's decoder, encoder, engine and generators are compiled out.
- Audio systems: WASAPI (Windows), PulseAudio and ALSA (Linux), CoreAudio (macOS). No DirectSound, WinMM or JACK.
- The wrapper asks for float32 at the engine's rate and channel count; miniaudio converts to what the device wants.
  Callbacks are not forced to a fixed size (`noFixedSizedCallback`), because the renderer takes any size.
- Device ids are `<audio system>:<hex of miniaudio's id bytes>`: stable, and refused by a context of another system.
- Timing is measured in the audio callback (gap between callbacks, time spent in the managed callback) for the
  dropout test of increment 4.
- Only `hbk_ma_*` symbols are exported by the output library, and `hbk_st_*` by the stretcher.

## Video

```
bash scripts/build-ffmpeg-video.sh              # on Linux: Linux and Windows
bash scripts/build-ffmpeg-video.sh osx-arm64    # on an Apple Silicon Mac
```

An optional second FFmpeg 9.0.3, with its libraries suffixed `-hbkv` (`avcodec-hbkv-63.dll`, `libavcodec-hbkv.so.63`,
`libavcodec-hbkv.63.dylib`, and likewise avformat, avutil and swscale 10) so that it can be loaded in the same process as
the audio one (`-hibiki`) without either seeing the other: the two have the same function names, and only the
file names, and loading each wrapper without making its names global, keep them apart. `tests/coexist_smoke.c` checks
that: through the wrapper of each build, only that build opens what it has (WAV for the audio one, WebM for the video
one). It has demuxers for WebM/Matroska, MP4 and Ogg, decoders for VP8, VP9, Theora and AV1 (dav1d 1.5.5, built by the
script and linked in statically; FFmpeg's own AV1 decoder, which only works with hardware, is built on Windows and macOS
next to it), the system's hardware decoding for VP9 and AV1 (Direct3D 11 on Windows, VideoToolbox on macOS; none on Linux,
where VAAPI would make libva a requirement for the whole library), and swscale; with `HBK_VD_SYSTEM_CODECS`, H.264 and
HEVC go to the system's decoders (`shim/hbk_system_mf.c` on Windows, which needs the two filters in its build that
put in start codes, and loads Media Foundation when first wanted, so the library also loads without it;
`shim/hbk_system_vt.c` on macOS); no audio decoders and no network. On Linux and Windows the same wrapper is built again, as
`libhibiki_video_av60.so` to `av63` (`hibiki_video_av60.dll` ...) (`scripts/build-video-external.sh`, run by the script above), with `HBK_VD_EXTERNAL`
and against the headers of FFmpeg 6.1, 7.0, 8.0 and 9.0, for the FFmpeg a user has: its libraries have the ordinary names
(`libavcodec.so.60` ...), which the system's loader or the managed code binds; it shows H.264 and HEVC only, restricts
the containers and takes no other protocol, and has no hardware decoding. Each version is also built here, with decoders,
as a stand-in for the tests: never packaged, only kept under `build/video-external-<rid>/<avcodec major>` (the
managed tests read the folder named by `HIBIKI_EXTERNAL_FFMPEG`). The audio build is not touched. It is in the package `Hibiki.Audio.Video.Native`, about 8.5 MB unpacked on
Linux, most of it dav1d inside avcodec.

Needs what the audio build needs, and meson and ninja for dav1d (`apt install meson ninja-build`, `brew install meson
ninja`). Source, objects and installed headers go in their own folders under `HIBIKI_FFMPEG_WORK`; the output goes to
`Hibiki.Audio.Video.Native/runtimes/<rid>/native`.

The win-x64 video build needs a mingw-w64 newer than 8.0 for the AV1 Direct3D types: Ubuntu 24.04's (11.0) has them,
22.04's does not and the script stops at `av1_d3d11va is missing`. So CI builds it in a job of its own on 24.04, and
linux-x64 stays on 22.04, whose glibc is the one the libraries need.

`hibiki_video` opens the best video stream of a file or of a stream the caller reads (`hbk_vd_stream`, as for audio),
skipping cover pictures, and delivers BGRA pictures with their time and duration, optionally reduced to fit a box.
Colours are converted by swscale from what the frame says (BT.709 from 720 lines up when it says nothing). Transparency is
not supported: the VP8, VP9 and AV1 decoders here ignore the second layer WebM and MP4 use for it, and A is always 255. A seek goes to the keyframe before the time, decodes on and drops what
precedes it: `hbk_vd_seek` makes the next picture read the one shown at that time, and a time past the end gives the
last picture. Unlike audio, a seek does not open the file again; FFmpeg's seek within a file already read is reliable for
video. Time zero is the container's start time. `hbk_vd_read` with no buffer decodes and drops a picture, for catching up.
Damaged packets are skipped, 50 in a row or an I/O error is a failure, as for audio.

With `hardware` set, VP9 and AV1 are opened on the system's decoder; the first picture decides whether that works (a GPU
may not know a profile, or a size: the 96x64 test clips are refused by most), and if not, the source is taken back to the
start and the processor's decoder opened. That is why a source that cannot seek is never tried. Each picture is copied back
to ordinary memory as it comes out, since the hardware has only a few surfaces and the seek holds some. A device lost
midway ends in the same failure as damaged data. `hbk_vd_info.hardware` says what happened; the tests only print it,
because the machines differ.

`tests/video_smoke.c` decodes the clips in `tests/fixtures/video` (`make-fixtures.sh` makes them: red for half a second,
blue for half a second, with a white square moving along the top; VP8, VP9, AV1, Theora, VP9 with AAC in MP4, a
720-line one with no colour tags, and an M4A with only a cover picture) and checks codecs, sizes, times, colours, seeking
(forward, back, between pictures, past the end), size limits, input through callbacks (seekable or not), cancelling, and
a cut-off file.
