using Hibiki.Audio.Backends;

namespace Hibiki.Audio;

public enum AudioSourceKind
{
    File = 1,
    Stream = 2,

    /// <summary>The source brings its own decoder, for generated audio or formats the backend does not know.</summary>
    Decoder = 3,
}

/// <summary>
/// What the engine plays: a file, a managed stream, or a decoder of your own. Describes the source and opens nothing;
/// a file source can be opened as often as you like, a stream source once.
/// </summary>
public sealed class AudioSource
{
    private readonly Func<AudioFormat, IAudioDecoder>? _createDecoder;
    private int _streamTaken;
    private volatile float _gain = 1;

    private AudioSource(AudioSourceKind kind, string? path, Stream? stream, bool leaveOpen, Func<AudioFormat, IAudioDecoder>? createDecoder)
    {
        Kind = kind;
        Path = path;
        Stream = stream;
        LeaveOpen = leaveOpen;
        _createDecoder = createDecoder;
    }

    public AudioSourceKind Kind { get; }

    /// <summary>The file's path, for <see cref="AudioSourceKind.File"/>.</summary>
    public string? Path { get; }

    /// <summary>The stream, for <see cref="AudioSourceKind.Stream"/>.</summary>
    public Stream? Stream { get; }

    /// <summary>Whether the stream is left open when the decoder is disposed.</summary>
    public bool LeaveOpen { get; }

    /// <summary>
    /// A factor on this source's samples, for loudness normalisation: 1 leaves them alone, and above 1 the peaks are left
    /// to the limiter. It is applied as the source is decoded, so each source keeps its own through a change to the next.
    /// A change while it plays is heard once what is already buffered has played. May be set from any thread.
    /// </summary>
    public float Gain
    {
        get => _gain;
        set
        {
            if (!float.IsFinite(value) || value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Gain must be zero or more.");

            _gain = value;
        }
    }

    /// <summary>A file on disk. Whether it exists and is audio shows when it is opened.</summary>
    public static AudioSource FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new AudioSource(AudioSourceKind.File, path, null, false, null);
    }

    /// <summary>
    /// A readable stream, seekable or not (a source that cannot seek cannot be sought in), read from where it is now.
    /// It is read on threads of the engine's own, not the one that opened it. Unless <paramref name="leaveOpen"/>,
    /// the engine disposes it when done with it, and also when <see cref="AudioEngine.OpenAsync"/> or
    /// <see cref="AudioEngine.SetNextAsync(AudioSource?, CancellationToken)"/> fails.
    /// </summary>
    public static AudioSource FromStream(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("The stream cannot be read.", nameof(stream));

        return new AudioSource(AudioSourceKind.Stream, null, stream, leaveOpen, null);
    }

    /// <summary>
    /// Your own decoder. <paramref name="createDecoder"/> gets the engine's format and returns a decoder that delivers
    /// exactly that format; the engine disposes it. It is called each time the source is opened, on the engine's
    /// decoder thread, or for <see cref="AudioEngine.SetNextAsync(AudioSource?, CancellationToken)"/> on a thread pool thread.
    /// </summary>
    public static AudioSource FromDecoder(Func<AudioFormat, IAudioDecoder> createDecoder)
    {
        ArgumentNullException.ThrowIfNull(createDecoder);
        return new AudioSource(AudioSourceKind.Decoder, null, null, false, createDecoder);
    }

    /// <summary>Opens a custom source, or a file or stream through <paramref name="backend"/>.</summary>
    internal IAudioDecoder Open(IAudioDecoderBackend? backend, AudioFormat format, CancellationToken cancellationToken = default)
    {
        if (_createDecoder is not null)
            return _createDecoder(format);

        if (backend is null)
            throw new InvalidOperationException("Files and streams need a decoder backend; the engine was built without one.");

        if (Stream is not null && Interlocked.Exchange(ref _streamTaken, 1) != 0)
            throw new InvalidOperationException("This stream source has been opened already; make a new one.");

        return backend.Open(this, format, cancellationToken);
    }

    /// <summary>For an open that failed: a stream not to be left open goes with it.</summary>
    internal void Discard()
    {
        if (!LeaveOpen)
            Stream?.Dispose();
    }
}
