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

- **Late callback:** the device called after more than its whole buffer had passed since the previous call (the
  backend's default, 6 periods of 512 frames, 64 ms; `--periods` changes it and the device may report other sizes. The
  runs below were made at 3 and 4 periods, before the default became 6). The device has then run out of audio. Measured in the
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

## Result of the 10-minute run (Windows, 2026-12-06): FAIL

Defaults, WASAPI on the owner's PC, twice: 2 late callbacks the first time, 1 the second, 0 ring underruns. Almost
all of the 9,400 collections paused 3 ms (median), 6-7 ms (p99); the rest of the time was clean. The dropout both times
was one collection about six minutes in, a **blocking generation 2 collection triggered by a large object allocation
that paused every thread for about 1.5 s** (1,563 ms and 1,532 ms). The two runs agree, so it is not a one-off. The
machine's memory load was 68%, so it was not memory pressure. Over the minutes before it the run had five times as many
generation 2 collections as normal (the large object heap churn, which is mine and aggressive), and afterwards the
rate went back down.

A forced blocking, compacting collection of the 300 MB heap takes 0.7 to 1.8 s in this setup (31 late callbacks in two
minutes at one every 3 s), so any managed code, including a callback, is lost when the runtime does one.

### What causes it, from two more 10-minute runs (same machine and day)

| Run | Longest pause | Gen 2 collections | Late callbacks |
|---|---|---|---|
| defaults (large arrays on, default latency mode), twice | 1,532 to 1,563 ms (blocking gen 2, reason "large allocation") | 74 and 78 | 2 and 1 |
| `--no-large` (no large object heap churn) | 37 ms (a gen 1) | 9 | 1 (gap 32.9 ms) |
| `--latency-mode sustained` (large arrays on) | 40 ms (a young collection during a background one) | 168, all background | 1 (gap 35.1 ms) |

So the 1.5 s blocking collection comes from the large-array churn, and either avoiding that churn or
`GCLatencyMode.SustainedLowLatency` removes it. What is left is the tail of ordinary young collections, which under this
load reach 30 to 40 ms about once in ten minutes (median 3 ms, p99 6 to 7 ms) and so overrun the 32 ms device buffer by a
few milliseconds. More device buffering would absorb them; that has not been measured yet.

### How much buffering? `scripts/dropout-sweep.ps1` (same machine, 2026-12-06)

The script runs the test over and over, never two at once: 12 two-minute screening runs (4, 5 and 6 periods of 512 frames
= 43, 53, 64 ms; large arrays on and off; default GC and `SustainedLowLatency`), then, for each GC mode, a ten-minute
validation of the smallest buffer that was clean in screening, with the harshest load (large arrays on).

- All 12 screening runs were clean, so screening could not tell the sizes apart (the events are rarer than two minutes).
  Both modes therefore picked 4 periods (42.7 ms).
- **Default GC, 4 periods, 10 min: dropout.** The same 1.7 s blocking generation 2 collection ("large allocation") at 6:03,
  the third time it appeared at about six minutes in. No buffer size can cover a 1.7 s pause.
- **`SustainedLowLatency`, 4 periods, 10 min: clean.** Longest pause 38.9 ms (a young collection), longest callback gap
  31.5 ms against the 42.7 ms buffer, 169 generation 2 collections (all background).

So with this load, buffering handles the young-collection tail, and only `SustainedLowLatency` or no large-array churn
handles the long blocking collection. A 43 ms buffer is not generous: the longest young pause seen in any run is 40 ms.
Five or six periods were not validated for ten minutes.

## Limits

- It measures the callback's deadline, not what is heard: a pass does not mean the output is free of artefacts.
- Windows shared-mode WASAPI and the PulseAudio of WSLg are the only systems tried. On the owner's PC the default device
  is a virtual one (SteelSeries Sonar); even without load its callbacks show a longest gap of about 21 ms of the 32 ms
  buffer, so the margin is smaller than the buffer suggests.
- The pause figures come from the runtime's own suspension events (`GCSuspendEEBegin` to `GCRestartEEEnd`).
