namespace Hibiki.Audio.Miniaudio;

public static class MiniaudioAudioEngineBuilderExtensions
{
    /// <summary>
    /// Plays through the platform's audio system, on the default device unless <paramref name="deviceId"/> names one.
    /// To set <see cref="MiniaudioOutputBackend.Periods"/> or list devices, create the backend yourself and call
    /// <see cref="AudioEngineBuilder.UseOutput"/>.
    /// </summary>
    /// <exception cref="Backends.AudioBackendException">The native library is missing, or no audio system works.</exception>
    public static AudioEngineBuilder UseMiniaudio(this AudioEngineBuilder builder, string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseOutput(MiniaudioOutputBackend.Create(), deviceId);
    }
}
