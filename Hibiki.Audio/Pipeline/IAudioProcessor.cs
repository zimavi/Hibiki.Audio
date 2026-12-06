namespace Hibiki.Audio.Pipeline;

/// <summary>
/// A stateful processor. Registering it hands it to the engine, which disposes it after it has been removed and the
/// audio thread can no longer reach it. An instance can be registered once.
/// </summary>
public interface IAudioProcessor : IDisposable
{
    /// <summary>Called once, on the registering thread, before the audio thread sees the processor. May allocate.</summary>
    /// <param name="maximumBlockSize">The most frames one <see cref="Process"/> call gets.</param>
    void Prepare(
        AudioFormat format,
        int maximumBlockSize
    );

    /// <summary>Modifies a block in place on the audio thread: no blocking, no allocation, do not keep the span.</summary>
    void Process(
        Span<float> samples,
        in AudioProcessingContext context
    );

    /// <summary>
    /// Clears delay lines and other history after a discontinuity. Runs on the audio thread, never during
    /// <see cref="Process"/>, so the same restrictions apply.
    /// </summary>
    void Reset();
}
