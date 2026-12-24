# Hibiki Audio (ヒビキ)

A cross-platform audio engine for .NET: FFmpeg decoding, miniaudio output, time stretching and a managed DSP pipeline.

**Status: early prerelease.** The API may change. Hibiki plays files and .NET streams, supports device switching,
real-time DSP and analysis taps, and has NativeAOT smoke tests. See the [wiki](https://github.com/zimavi/Hibiki.Audio/wiki)
for the public API, audio formats, limitations and platform details.

## Installation

Requires .NET 10. Supported native targets:

| Runtime | Output | Minimum platform |
|---|---|---|
| win-x64 | WASAPI | 64-bit Windows |
| linux-x64 | PulseAudio or ALSA | glibc 2.35 |
| osx-arm64 | CoreAudio | macOS 15, Apple Silicon |

Install the default backends, time stretching and their native libraries from
[NuGet.org](https://www.nuget.org/packages/Hibiki.Audio.Full) with one command:

```bash
dotnet add package Hibiki.Audio.Full --prerelease
```

Applications that need only the engine can use `Hibiki.Audio`; choose `Hibiki.Audio.Miniaudio` and/or
`Hibiki.Audio.FFmpeg` separately as needed, plus `Hibiki.Audio.Stretch` to keep or shift pitch. Each brings its respective native package and the core.
Native libraries are selected by runtime identifier; no separate native build is necessary when consuming these packages.

```csharp
using Hibiki.Audio;
using Hibiki.Audio.FFmpeg;
using Hibiki.Audio.Miniaudio;
using Hibiki.Audio.Stretch;

await using var engine = new AudioEngineBuilder().UseMiniaudio().UseFFmpeg().UseStretch().Build();
var finished = new TaskCompletionSource();
engine.Ended += (_, _) => finished.TrySetResult();
engine.Error += (_, e) => finished.TrySetException(e.Exception);
await engine.OpenAsync(AudioSource.FromFile("song.flac"));
await engine.PlayAsync();
await finished.Task;
```

## Video (optional, experimental)

`Hibiki.Audio.Video` decodes the picture of a file or stream (VP8, VP9, Theora and AV1) and hands
it to you as BGRA frames that follow a clock you give it, usually `engine.Position`. It is separate from the audio
engine, is not part of `Hibiki.Audio.Full`, and brings its own second FFmpeg build. It decodes in software, or, with
`VideoOptions.HardwareDecoding`, VP9 and AV1 on the graphics hardware through Direct3D 11 on Windows and VideoToolbox on
macOS (not on Linux); where that cannot be had it falls back to software, and `VideoInfo.UsesHardware` says which.
It asks the same of Windows's own H.264 and HEVC decoders. With an FFmpeg of the user's (see below) those codecs go to
the hardware too: Direct3D 11 on Windows,
VAAPI or else NVDEC on Linux, where that FFmpeg was built with them.
Drawing the frames is up to the application.

The package ships no H.264 or HEVC decoder. With `VideoOptions.SystemCodecs` it uses the operating system's own where
there is one. Both are part of macOS. On Windows H.264 is built in (not in the N editions without the Media Feature
Pack) and HEVC needs the "HEVC Video Extensions" from the Microsoft Store. `VideoSupport.DecoderFor("hevc", options)` says who
would decode a codec. Only 8-bit 4:2:0 H.264 and HEVC Main and Main 10 are shown; other profiles, 10-bit H.264 among
them, are refused.

Linux has no such decoder, so with `SystemCodecs` the package uses the FFmpeg libraries the system has installed
(libavcodec 60 to 63: FFmpeg 6.1, 7, 8 and 9, as distributions and the Flatpak runtimes ship them), for H.264 and HEVC
only, and whatever that build can decode: 10-bit H.264 as well. `VideoOptions.FFmpegFolder` names a folder of such libraries
instead (a full path, from the person using the application: loading libraries runs their code). One FFmpeg is loaded per
process and stays, so a change of folder needs a restart; `VideoSupport.LoadExternalFFmpeg` loads one by itself and says
how that went (`ExternalFFmpegStatus`: loaded with its version, not found, too old, a library missing, no H.264 or HEVC
decoder in that build, restart needed). The package ships a small wrapper for each version and no FFmpeg of those. The
wrapper opens only Matroska, MP4 and Ogg files, no playlists or protocols, whatever the user's build has. A crash in that
FFmpeg is a crash of the application. On Windows only a folder can be named (DLLs such as `avcodec-62.dll`, from a shared
build), and it takes the place of the operating system's decoders; macOS keeps to its own for now.

```csharp
using Hibiki.Audio.Video;

if (VideoProbe.Probe(VideoSource.FromFile("clip.webm")) is not null)
{
    using var video = VideoDecoder.Open(VideoSource.FromFile("clip.webm"), () => engine.Position);
    // on each display frame:
    using var frame = video.TryGetFrame(); // the newest picture due now, or null if there is nothing new
    // after a seek of the audio: video.Seek(position)
}
```

The decoder catches up with a clock that jumps by itself; `Seek` makes it exact. `Pause` stops decoding while the
pictures are not shown, and `Resume` brings it back to the clock. Frames are leased: dispose each one.

## Building from source

The native libraries are not in the Git repository. Build them for your platform before running the player or native
integration tests.

| Platform | Output library | FFmpeg |
|---|---|---|
| Windows | `pwsh scripts/build-native.ps1` | `wsl bash scripts/build-ffmpeg.sh win-x64` |
| Linux | `bash scripts/build-native.sh` | `bash scripts/build-ffmpeg.sh linux-x64` |
| macOS (Apple Silicon) | `bash scripts/build-native.sh` | `bash scripts/build-ffmpeg.sh osx-arm64` |

See [native build instructions](https://github.com/zimavi/Hibiki.Audio/tree/master/Hibiki.Audio.Native)
for the required tools. The FFmpeg build verifies a pinned source archive checksum.

```
dotnet build Hibiki.Audio.slnx
dotnet test --project Hibiki.Audio.Tests/Hibiki.Audio.Tests.csproj
dotnet test --project Hibiki.Audio.IntegrationTests/Hibiki.Audio.IntegrationTests.csproj   # needs the native libraries
dotnet run -c Release --project Hibiki.Audio.Benchmarks -- --filter '*'   # ring, pipeline and audio callback; takes a while
```

That the engine works compiled with NativeAOT is checked by publishing a test program and running it (`linux-x64` on
Linux):

```
dotnet publish Hibiki.Audio.AotTest -c Release -r win-x64 -p:PublishAot=true -o artifacts/aot
artifacts/aot/Hibiki.Audio.AotTest
```

It needs the native libraries, and on Windows the Visual C++ build tools. If the restore stops on a vulnerability warning
for `Microsoft.DotNet.ILCompiler`, update the .NET SDK. If linking says `vswhere.exe` is not recognized, add
`C:\Program Files (x86)\Microsoft Visual Studio\Installer` to `PATH`.

## Trying it

With the native libraries built, this plays a file and prints the keys: play/pause, seek, volume, the output device, a few
crude effects to switch on and off, and a line of diagnostics.

```
dotnet run --project Hibiki.Audio.Player -c Release -- "path/to/song.flac"
```

## Packages and releases

See [packaging and releasing](https://github.com/zimavi/Hibiki.Audio/wiki/Packaging-and-Releasing) for the package
layout, versioning and native assets, and [RELEASING.md](https://github.com/zimavi/Hibiki.Audio/blob/master/RELEASING.md)
for maintainers. FFmpeg's corresponding source, build records and licenses are provided in its native package and
the GitHub release assets; see [native licensing](https://github.com/zimavi/Hibiki.Audio/blob/master/Hibiki.Audio.Native/LICENSING.md).

## Garbage collection and the audio callback

### The limitation

The DSP pipeline is C# and runs inside the output device's callback. A .NET garbage collection suspends every managed
thread, that one included, so a pause longer than the device buffer holds is heard as a dropout. Hibiki's own callback
path allocates nothing, but the pause is caused by whatever the whole process allocates, and Hibiki cannot prevent it.
Playback is therefore only as reliable as the host application's memory behaviour.

### What was measured

With `Hibiki.Audio.DropoutTest`: Windows, WASAPI, one machine with 20 logical processors, a synthetic load of a
300 MB live object graph and two threads allocating 100 MB/s each, including large arrays. Under that load the managed
heap peaked at 2.5 to 3 GB, 0.5 to 0.76 GB of it on the large object heap. It is a stress test, harsher than a music
player is likely to be; no real application has been measured.

- Ordinary collections pause for about 3 ms (99% under 7 ms), with a tail of 30 to 40 ms about once in ten minutes.
- With large-array churn and the default GC, a **blocking generation 2 collection of 1.5 to 1.7 s** came about six
  minutes into each ten-minute run. No device buffer covers that.
- Without large-array churn, or with `GCLatencyMode.SustainedLowLatency`, that long collection did not happen. With
  `SustainedLowLatency` a 43 ms buffer (4 periods) got through ten minutes without a dropout (one run).
- Server GC collects far less often but pauses longer (99th percentile 18 to 23 ms against 7 ms) and uses more memory.
  It still had a 2 s collection in one of two runs.
- Keeping Hibiki's ring buffer in unmanaged memory changed nothing measurable: it is a single 192 KB array that the
  collector never scans. The experiment was removed.

Not measured: Linux over a long run, a real application, and `SustainedLowLatency` with the default 6 periods.

### What Hibiki does

- The device buffer is `MiniaudioOutputBackend.Periods` blocks of 512 frames, 6 by default (64 ms at 48 kHz). This is
  provisional. More periods ride out longer young-collection pauses at the cost of delay; they do not help against a
  collection of a second or more.
- Hibiki never changes GC settings. They are the host application's.

### Recommended practices for host applications

- **Avoid churning large objects while audio plays.** Arrays of 85,000 bytes or more go to the large object heap.
  Reuse them or rent them from `ArrayPool<T>.Shared`: this matters for decoded images, file and network buffers and
  large temporary collections.
- **Consider `GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency` while playing**, and restore the previous
  value afterwards. It needs background GC (on by default) and lets the heap grow further before a blocking collection,
  so watch memory use. It is optional.
- **Keep Workstation GC** (the default for desktop applications) in a process that plays audio.
- **Do not call `GC.Collect`** during playback. A forced compacting collection of the test's heap paused for 0.7 to
  1.8 s.
- **Keep processors and taps real-time safe:** no allocation, locks, I/O or waiting. Hand analysis to another thread
  with `AudioTapBuffer`. The first call of a callback or tap may be JIT-compiled on the audio thread; a processor is run
  once on a silent block, then reset, while it is registered.
- **Measure your own application.** `Hibiki.Audio.DropoutTest` takes the load as options (`--help`), and
  `scripts/dropout-sweep.ps1` and `scripts/gc-compare.ps1` compare buffer sizes and GC modes.

Licensed under [Apache-2.0](https://github.com/zimavi/Hibiki.Audio/blob/master/LICENSE.txt). Third-party components: [THIRD-PARTY-NOTICES.md](https://github.com/zimavi/Hibiki.Audio/blob/master/THIRD-PARTY-NOTICES.md).
