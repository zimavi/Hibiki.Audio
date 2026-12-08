# Hibiki.Audio.Native

The C layer: small flat wrappers with an opaque-handle interface, so the managed code never touches a miniaudio or
FFmpeg struct. One shared library per job.

| Library | Source | Status |
|---|---|---|
| `hibiki_miniaudio` (output) | `shim/hibiki_miniaudio.{h,c}` over the vendored miniaudio in `third_party/miniaudio` | built, tested against the null device and a real device |
| `hibiki_stretch` (time stretching) | `shim/hibiki_stretch.{h,cpp}` over the vendored Signalsmith headers in `third_party` | used by `Hibiki.Audio.Stretch` |
| `hibiki_ffmpeg` (decoding) | `shim/hibiki_ffmpeg.{h,c}` over Hibiki's FFmpeg build (below) | used by `Hibiki.Audio.FFmpeg`; tested by its format tests |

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
