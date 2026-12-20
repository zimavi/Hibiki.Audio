using Hibiki.Audio.Video.Interop;

namespace Hibiki.Audio.Video;

/// <summary>Finds out whether a source has video this package can show.</summary>
public static class VideoProbe
{
    /// <summary>
    /// The video of the source, or null when it has none this build can decode: no video stream, only cover pictures, a codec
    /// such as H.264 that is not included, or not a media file at all. A stream is left open, and rewound if it can seek.
    /// <see cref="VideoOptions.SystemCodecs"/> and <see cref="VideoOptions.FFmpegFolder"/> are the options that change the answer.
    /// </summary>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    /// <exception cref="IOException">The source cannot be read.</exception>
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; takes effect at the next read.</exception>
    public static VideoInfo? Probe(VideoSource source, CancellationToken cancellationToken = default)
        => Probe(source, new VideoOptions(), cancellationToken);

    /// <inheritdoc cref="Probe(VideoSource, CancellationToken)"/>
    public static VideoInfo? Probe(VideoSource source, VideoOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        var stream = source.Stream;
        var start = stream is { CanSeek: true } ? stream.Position : 0;

        var result = VideoNative.Open(source, 0, 0, options, VideoNative.SystemFlag(options), cancellationToken,
            out var handle, out var input);
        try
        {
            if (result == 0)
                return VideoNative.Describe(handle);

            return result is NativeMethods.NoVideo or NativeMethods.NoDecoder or NativeMethods.InvalidData
                ? null
                : throw VideoNative.Failure(result, source, input);
        }
        finally
        {
            handle.Dispose();
            input?.Release(); // the stream itself stays the caller's
            if (stream is { CanSeek: true })
                stream.Position = start;
        }
    }
}
