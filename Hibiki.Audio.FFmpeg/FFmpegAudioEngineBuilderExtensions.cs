namespace Hibiki.Audio.FFmpeg;

public static class FFmpegAudioEngineBuilderExtensions
{
    /// <summary>Plays files through FFmpeg. See <see cref="FFmpegDecoderBackend"/>.</summary>
    /// <exception cref="Backends.AudioBackendException">The native libraries are missing or do not match.</exception>
    public static AudioEngineBuilder UseFFmpeg(this AudioEngineBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseDecoder(FFmpegDecoderBackend.Create());
    }
}
