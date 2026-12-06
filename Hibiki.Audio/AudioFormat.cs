namespace Hibiki.Audio;

/// <summary>Interleaved Float32 PCM. A frame holds one sample per channel.</summary>
public readonly record struct AudioFormat(
    int SampleRate,
    int Channels
);
