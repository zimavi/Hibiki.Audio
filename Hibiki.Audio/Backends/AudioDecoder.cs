namespace Hibiki.Audio.Backends;

/// <summary>What a source is, as the decoder found it. Describes the file or stream, not what the engine plays.</summary>
/// <param name="Codec">The codec's name, such as "flac" or "mp3"; for a custom source whatever it calls itself.</param>
/// <param name="SampleRate">The source's own rate; the decoder converts to the engine's.</param>
/// <param name="Channels">The source's own channel count.</param>
/// <param name="BitsPerSample">Null when the codec has no such thing (lossy codecs) or it is unknown.</param>
/// <param name="BitRate">Bits per second; null when unknown.</param>
public sealed record AudioSourceInfo(string Codec, int SampleRate, int Channels, int? BitsPerSample = null, long? BitRate = null);

/// <summary>
/// An open source that delivers interleaved Float32 frames in the engine's format (sample rate and channels): the
/// decoder converts, since the core does not. No two members are ever called at once, but not always from the same
/// thread: reading and seeking happen on the engine's decoder thread, while a decoder for
/// <see cref="AudioEngine.SetNextAsync(AudioSource?, CancellationToken)"/> is created, and describes itself, on another.
/// </summary>
/// <remarks>
/// A decoder that can recover from damage (skip a bad packet) does so itself. Throwing means the source is beyond
/// saving: the engine then faults.
/// </remarks>
public interface IAudioDecoder : IDisposable
{
    AudioSourceInfo Info { get; }

    /// <summary>The length in frames of the engine's format, or null when it is not known (some streams).</summary>
    long? Length { get; }

    bool CanSeek { get; }

    /// <summary>
    /// Fills <paramref name="destination"/> with whole frames and returns how many; 0 means the end. A decoder may
    /// return fewer than asked before the end, but never 0 before it. May block on I/O.
    /// </summary>
    int Read(Span<float> destination);

    /// <summary>
    /// Moves so that the next frame read is frame <paramref name="frame"/> (counted in the engine's format), exactly.
    /// At or beyond <see cref="Length"/> the next read gives the end.
    /// </summary>
    /// <exception cref="NotSupportedException"><see cref="CanSeek"/> is false.</exception>
    void Seek(long frame);
}

/// <summary>Turns files and streams into <see cref="IAudioDecoder"/>s. Implemented by the FFmpeg backend.</summary>
public interface IAudioDecoderBackend
{
    /// <summary>
    /// Opens a file or stream source (a custom source brings its own decoder and does not come here). A stream is read
    /// from where it is, and the decoder disposes it with itself unless the source was made with leaveOpen. If this
    /// throws, the stream is not the decoder's: the engine disposes it. May be called while an earlier decoder from
    /// this backend is being read on another thread (<see cref="AudioEngine.SetNextAsync(AudioSource?, CancellationToken)"/>).
    /// </summary>
    /// <param name="format">What <see cref="IAudioDecoder.Read"/> must deliver.</param>
    /// <exception cref="AudioBackendException">The backend itself is not usable, for instance its native library is missing.</exception>
    /// <exception cref="IOException">The source cannot be read or is not audio the backend understands.</exception>
    /// <param name="cancellationToken">
    /// Gives up on opening; a backend that can stop part-way does. One that ignores it is still safe: the engine disposes
    /// what it returns.
    /// </param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    IAudioDecoder Open(AudioSource source, AudioFormat format, CancellationToken cancellationToken = default);
}
