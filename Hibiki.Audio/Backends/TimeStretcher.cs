namespace Hibiki.Audio.Backends;

/// <summary>
/// Changes how long audio lasts and how high it sounds, each on its own. The engine uses it to keep the pitch while the
/// speed changes, and to shift the pitch. Register one with <see cref="AudioEngineBuilder.UseTimeStretcher"/>; the
/// engine disposes it.
/// </summary>
/// <remarks>
/// Samples are interleaved. <see cref="Configure"/> is called once, while the engine is built. The other members run on
/// the audio thread: they must not block or allocate.
/// <para>
/// A stretcher reads ahead of what it gives out. The engine feeds it that lead with <see cref="Prime"/>, so that the
/// output carries on from the very frame the engine had reached, and afterwards keeps it fed that far ahead.
/// </para>
/// </remarks>
public interface ITimeStretcher : IDisposable
{
    /// <param name="maximumBlockSize">The most frames one <see cref="Process"/> call asks for.</param>
    /// <param name="maximumSpeed">The highest speed that will be asked for.</param>
    void Configure(AudioFormat format, int maximumBlockSize, double maximumSpeed);

    /// <summary>
    /// How many frames of input beyond the output's position are needed at a speed. Must not fall as the speed rises.
    /// </summary>
    int GetLead(double speed);

    /// <summary>Forgets earlier audio. The next output begins at the first frame of <paramref name="input"/>.</summary>
    /// <param name="input">The lead: <see cref="GetLead"/> frames.</param>
    /// <param name="speed">Input frames per output frame.</param>
    /// <param name="pitch">Frequency factor, 1 leaving the pitch as it is.</param>
    void Prime(ReadOnlySpan<float> input, double speed, double pitch);

    /// <summary>Fills all of <paramref name="output"/>, taking in all of <paramref name="input"/>.</summary>
    /// <param name="input">
    /// The frames that follow those already given. Their number against the output's sets the speed; it may be zero, and
    /// is at most <c>GetLead(maximumSpeed) + maximumBlockSize * maximumSpeed</c>.
    /// </param>
    /// <param name="pitch">Frequency factor, 1 leaving the pitch as it is.</param>
    void Process(ReadOnlySpan<float> input, Span<float> output, double pitch);
}
