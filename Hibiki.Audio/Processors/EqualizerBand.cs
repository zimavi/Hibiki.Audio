namespace Hibiki.Audio.Processors;

/// <summary>What a band of a <see cref="ParametricEqualizer"/> does.</summary>
public enum EqualizerFilterType
{
    /// <summary>Boosts or cuts around the frequency.</summary>
    Peak,

    /// <summary>Boosts or cuts everything below the frequency.</summary>
    LowShelf,

    /// <summary>Boosts or cuts everything above the frequency.</summary>
    HighShelf,

    /// <summary>Removes what is above the frequency.</summary>
    LowPass,

    /// <summary>Removes what is below the frequency.</summary>
    HighPass,

    /// <summary>Removes a narrow range around the frequency.</summary>
    Notch,
}

/// <summary>One band of a <see cref="ParametricEqualizer"/>.</summary>
/// <param name="Type">The kind of filter.</param>
/// <param name="Frequency">
/// Centre or corner frequency in Hz. A band at or above half the sample rate does nothing.
/// </param>
/// <param name="GainDb">Boost or cut in dB, -60 to 60. Used by peak and shelf bands only.</param>
/// <param name="Q">
/// 0.01 to 100. For peak and notch bands a higher value is narrower; for shelves it shapes the transition. For low-pass
/// and high-pass bands it is the resonance: the default is flat (Butterworth) at every slope, and the level at the
/// corner is Q times that of the passed range.
/// </param>
/// <param name="Slope">12, 24, 36 or 48 dB per octave. Used by low-pass and high-pass bands only.</param>
/// <param name="Enabled">A disabled band does nothing.</param>
public sealed record EqualizerBand(
    EqualizerFilterType Type,
    double Frequency,
    double GainDb = 0,
    double Q = EqualizerBand.DefaultQ,
    int Slope = 12,
    bool Enabled = true
)
{
    /// <summary>1/√2.</summary>
    public const double DefaultQ = 0.70710678118654757;
}
