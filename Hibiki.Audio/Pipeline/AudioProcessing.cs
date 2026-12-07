namespace Hibiki.Audio.Pipeline;

/// <summary>Where in the signal flow a callback runs. Lower stages run first.</summary>
public enum AudioPipelineStage
{
    /// <summary>Decoded PCM before DSP modifications.</summary>
    Input = 0,

    /// <summary>Corrective processing, normalization and corrective equalization.</summary>
    PreProcessing = 100,

    /// <summary>Tonal shaping, equalization, saturation and harmonic effects.</summary>
    Character = 200,

    /// <summary>Compression, expansion and dynamic range processing.</summary>
    Dynamics = 300,

    /// <summary>Stereo image, crossfeed, spatial effects and reverberation.</summary>
    Spatial = 400,

    /// <summary>Master gain, balance, final effects and analysis.</summary>
    PostProcessing = 500,
}

/// <summary>Order within a stage, lower first. Any <see cref="int"/> may be used instead.</summary>
public enum AudioProcessingPriority
{
    First = -1000,
    Highest = -200,
    High = -100,
    Normal = 0,
    Low = 100,
    Lowest = 200,
    Last = 1000,
}

/// <param name="FrameCount">Frames in this block; the span holds <c>FrameCount * Channels</c> samples.</param>
/// <param name="FramePosition">
/// Position of the block's first frame on the source's timeline, in engine-rate frames. At a speed other than 1 the next
/// block does not start <see cref="FrameCount"/> frames later.
/// </param>
/// <param name="StreamGeneration">Changes whenever the stream is replaced or moved (open, seek, stop).</param>
/// <param name="IsDiscontinuity">The block does not continue the one before it.</param>
public readonly record struct AudioProcessingContext(
    int SampleRate,
    int Channels,
    int FrameCount,
    long FramePosition,
    long StreamGeneration,
    AudioPipelineStage Stage,
    bool IsDiscontinuity
);

/// <summary>
/// Modifies a block in place. Runs on the audio thread: it must not block, allocate or keep the span.
/// </summary>
public delegate void AudioProcessingCallback(
    Span<float> samples,
    in AudioProcessingContext context
);

/// <summary>
/// Reads a block. Runs on the audio thread: it must not block or allocate, and the span is only valid during the call.
/// Hand expensive analysis to another thread, for example through <see cref="Analysis.AudioTapBuffer"/>.
/// </summary>
public delegate void AudioTapCallback(
    ReadOnlySpan<float> samples,
    in AudioProcessingContext context
);
