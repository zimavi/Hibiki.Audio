# Hibiki.Audio.Native

The C layer: small flat wrappers with an opaque-handle interface, so the managed code never touches a miniaudio or
FFmpeg struct. One shared library per half.

| Library | Source | Status |
|---|---|---|
| `hibiki_miniaudio` (output) | `shim/hibiki_miniaudio.{h,c}` over the vendored miniaudio in `third_party/miniaudio` | built, tested against the null device and a real device |
| `hibiki_ffmpeg` (decoding) | | not started (increment 6) |

## Build and test

```
cmake -S Hibiki.Audio.Native -B Hibiki.Audio.Native/build/<name>
cmake --build Hibiki.Audio.Native/build/<name> --config Release
ctest --test-dir Hibiki.Audio.Native/build/<name> -C Release --output-on-failure
```

Windows uses the installed Visual Studio (`-G "Visual Studio 18 2026" -A x64`, with a static C runtime, so no Visual C++
redistributable is needed). Linux uses gcc and needs nothing but libc: miniaudio loads PulseAudio and ALSA at run time.
Everything built lands in `build/<name>/out`.

`ctest` uses miniaudio's null device. To also open the real default device and play silence on it, configure with
`-DHBK_HARDWARE_TESTS=ON`, or run `out/miniaudio_smoke --real` (it lists the devices too).

## Choices

- Playback only. miniaudio's decoder, encoder, engine and generators are compiled out.
- Audio systems: WASAPI (Windows), PulseAudio and ALSA (Linux), CoreAudio (macOS). No DirectSound, WinMM or JACK.
- The wrapper asks for float32 at the engine's rate and channel count; miniaudio converts to what the device wants.
  Callbacks are not forced to a fixed size (`noFixedSizedCallback`), because the renderer takes any size.
- Device ids are `<audio system>:<hex of miniaudio's id bytes>`: stable, and refused by a context of another system.
- Timing is measured in the audio callback (gap between callbacks, time spent in the managed callback) for the
  dropout test of increment 4.
- Only `hbk_ma_*` symbols are exported.
