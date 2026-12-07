# Hibiki Audio (ヒビキ)

A cross-platform audio engine for .NET: FFmpeg decoding, miniaudio output, and a managed DSP pipeline.

**Status: early.** The engine, the DSP pipeline, miniaudio output and FFmpeg file decoding exist, but it has only been
tested against a virtual device and miniaudio's silent null device. Most file formats are tested; Monkey's Audio is not. Managed streams cannot be played yet. Nothing is published as a package. See the
[wiki](https://github.com/zimavi/Hibiki.Audio/wiki).

```csharp
using Hibiki.Audio;
using Hibiki.Audio.FFmpeg;
using Hibiki.Audio.Miniaudio;

await using var engine = new AudioEngineBuilder().UseMiniaudio().UseFFmpeg().Build();
await engine.OpenAsync(AudioSource.FromFile("song.flac"));
await engine.PlayAsync();
```

The native libraries are not in the repository and have to be built first: `scripts/build-native.ps1` (Windows) or
`scripts/build-native.sh` for output, and `scripts/build-ffmpeg.sh` (Linux or WSL) for decoding. See
[Hibiki.Audio.Native](Hibiki.Audio.Native/README.md).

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

Licensed under [Apache-2.0](LICENSE.txt). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
