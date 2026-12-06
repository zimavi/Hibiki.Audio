# Hibiki Audio (ヒビキ)

A cross-platform audio engine for .NET: FFmpeg decoding, miniaudio output, and a managed DSP pipeline.

**Status: early. Nothing plays yet**; the DSP pipeline exists. See [docs/STATUS.md](docs/STATUS.md),
the [specification](docs/HibikiAudio.md), the [implementation plan](docs/implementation-plan.md) and the
[architecture notes](docs/architecture.md).

```
dotnet build Hibiki.Audio.slnx
dotnet test --project Hibiki.Audio.Tests/Hibiki.Audio.Tests.csproj
```

Licensed under [Apache-2.0](LICENSE.txt). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
