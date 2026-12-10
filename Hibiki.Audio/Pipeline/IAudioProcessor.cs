namespace Hibiki.Audio.Pipeline;

/// <summary>
/// A stateful processor. Registering it hands it to the engine, which disposes it after it has been removed and the
/// audio thread can no longer reach it. An instance can be registered once.
/// </summary>
/// <remarks>
/// Registering warms the processor up on the registering thread, so that the JIT does not have to compile it in the
/// audio callback: after <see cref="Prepare"/> it gets one <see cref="Process"/> call with a full block of silence
/// (<see cref="AudioProcessingContext.StreamGeneration"/> 0, which no stream has) and then <see cref="Reset"/>, which
/// must leave no trace of it. If any of the three throws, registering throws, nothing is registered and the processor
/// is still the caller's.
/// </remarks>
public interface IAudioProcessor : IDisposable
{
    /// <summary>Called once, on the registering thread, before the audio thread sees the processor. May allocate.</summary>
    /// <param name="maximumBlockSize">The most frames one <see cref="Process"/> call gets.</param>
    void Prepare(
        AudioFormat format,
        int maximumBlockSize
    );

    /// <summary>
    /// How many frames this processor delays the sound by (a lookahead, a linear-phase filter): what comes out of it is
    /// that much later than what went in. Read once, after <see cref="Prepare"/>, and not allowed to change afterwards.
    /// The engine takes it off the position it reports, so that the position is that of what is heard. A processor that
    /// delays nothing leaves it at 0.
    /// </summary>
    /// <remarks>
    /// The tail still inside the processor when a source ends is not played out: the end of a song loses up to this many
    /// frames of the effect's output.
    /// </remarks>
    int LatencyFrames => 0;

    /// <summary>Modifies a block in place on the audio thread: no blocking, no allocation, do not keep the span.</summary>
    void Process(
        Span<float> samples,
        in AudioProcessingContext context
    );

    /// <summary>
    /// Clears delay lines and other history after a discontinuity. Runs on the audio thread (once also while
    /// registering), never during <see cref="Process"/>, so the same restrictions apply.
    /// </summary>
    void Reset();
}
