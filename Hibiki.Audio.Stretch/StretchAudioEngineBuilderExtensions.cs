namespace Hibiki.Audio.Stretch;

public static class StretchAudioEngineBuilderExtensions
{
    /// <summary>Makes <see cref="AudioEngine.KeepPitch"/> and <see cref="AudioEngine.PitchShift"/> available.</summary>
    /// <exception cref="Backends.AudioBackendException">The native library is missing or of another version.</exception>
    public static AudioEngineBuilder UseStretch(this AudioEngineBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseTimeStretcher(SignalsmithTimeStretcher.Create());
    }
}
