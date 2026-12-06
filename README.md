# Hibiki Audio (ヒビキ)

A cross-platform audio engine for .NET: FFmpeg decoding, miniaudio output, and a managed DSP pipeline.

**Status: early. Nothing plays yet**; the DSP pipeline exists.

```
dotnet build Hibiki.Audio.slnx
dotnet test --project Hibiki.Audio.Tests/Hibiki.Audio.Tests.csproj
```

## Garbage collection and the audio callback

The DSP pipeline is C# and runs inside the output device's callback, so a .NET garbage collection that suspends the
process for longer than the device buffer holds is heard as a dropout. What was measured with
`Hibiki.Audio.DropoutTest` (Windows, WASAPI, a 300 MB live heap and two threads allocating 100 MB/s; details and
method in its README):

- Ordinary collections pause for about 3 ms (99% under 7 ms), with a tail of 30 to 40 ms about once in ten minutes.
- With large-array churn (arrays over 85 KB, the large object heap) and the default GC, a **blocking generation 2
  collection of 1.5 to 1.7 s** came about six minutes in, every time. No buffer covers that.
- `GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency` removed it, and so did not churning large arrays. With
  it, a 43 ms buffer (4 periods) passed ten minutes; 5 and 6 periods were not run that long.

So Hibiki has two things to offer the host application:

- **The buffer.** `MiniaudioOutputBackend.Periods` (512 frames each) defaults to 6, 64 ms at 48 kHz. This is
  provisional: it is to be revisited when Hibiki runs under a real application's load. More periods cost delay.
- **Nothing else.** Hibiki never changes GC settings. Whether to use `SustainedLowLatency`, or to avoid large-array
  churn in the host, is the application's decision.

These numbers come from a synthetic load on one machine; they say where the risk is, not that the engine is reliable
in a given application. The dropout test stays in the repository to be run again against a new .NET version, a new
buffer default or a change to the callback path.

Licensed under [Apache-2.0](LICENSE.txt). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
