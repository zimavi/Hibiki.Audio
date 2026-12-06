# Hibiki.Audio.DropoutTest

The go/no-go for running C# audio processing in the device callback: do .NET garbage collections make it miss its
deadline? The program plays a synthetic sine through the real renderer, pipeline (gain, a filter callback, balance, a
tap read by an analysis thread) and safety stage on a real output device, while load threads put the GC under
pressure, and it counts the dropouts.

```
scripts/build-native.ps1      (or .sh, once, to place the native library)
dotnet run -c Release --project Hibiki.Audio.DropoutTest -- --minutes 10 --forced-minutes 2
dotnet run -c Release --project Hibiki.Audio.DropoutTest -- --help
```

Output is silent by default (`--volume 0` does the same work as audible output). `--list` shows the devices,
`--device <id>` picks one, `--null` uses miniaudio's null device when there is no sound hardware. The exit code is 0
for no dropouts, 1 for dropouts, 2 when it could not run.

## What counts as a dropout

- **Late callback:** the device called after more than its whole buffer had passed since the previous call (3 periods
  of 512 frames, 32 ms; the device may report other sizes). The device has then run out of audio. Measured in the
  native callback, so time spent suspended by the GC counts.
- **Ring underrun:** the renderer found its ring empty while playing.

The verdict of the measured run is a pass with none of either. A second phase (`--forced-minutes`) adds a forced
blocking, compacting collection of everything every 3 s; it is reported but not part of the verdict.

## The load, and why its defaults are a judgment

A live heap of about 300 MB of linked objects (`--heap-mb`), two threads (`--load-threads`) allocating 100 MB/s each
of short-lived arrays plus a few large-object-heap arrays (`--churn-mb`), and replacing old objects at 20,000 per second
each (`--mutations`). The GC is the default one: workstation, concurrent, no settings changed. Code is warmed up for 5 s
first so the JIT is out of the way.

The mutation rate matters most. Each write of a reference into the old heap dirties a card that every young collection
must scan, so pauses grow with it (30-second runs on the owner's Windows PC, 2026-12-06, WASAPI):

| `--mutations` | median pause | longest pause | late callbacks |
|---|---|---|---|
| 2,000 | 0.8 ms | 2.8 ms | 0 |
| 20,000 (default) | 3.0 ms | 6.2 ms | 0 |
| 100,000 | 10.1 ms | 51.2 ms | 1 |

Whether 20,000 is realistic for Shirabe is not known; measure the real app before trusting a pass.

## Limits

- It measures the callback's deadline, not what is heard: a pass does not mean the output is free of artefacts.
- Windows shared-mode WASAPI and the PulseAudio of WSLg are the only systems tried. On the owner's PC the default device
  is a virtual one (SteelSeries Sonar); even without load its callbacks show a longest gap of about 21 ms of the 32 ms
  buffer, so the margin is smaller than the buffer suggests.
- The pause figures come from the runtime's own suspension events (`GCSuspendEEBegin` to `GCRestartEEEnd`).
