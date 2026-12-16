namespace Hibiki.Audio.Video;

/// <summary>A file or a managed stream to decode video from. Describes the source and opens nothing.</summary>
public sealed class VideoSource
{
    private VideoSource(string? path, Stream? stream, bool leaveOpen)
    {
        Path = path;
        Stream = stream;
        LeaveOpen = leaveOpen;
    }

    public string? Path { get; }

    public Stream? Stream { get; }

    /// <summary>Whether the stream is left open when the decoder is disposed.</summary>
    public bool LeaveOpen { get; }

    public static VideoSource FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new VideoSource(path, null, false);
    }

    /// <summary>A stream that can seek decodes more files and can be seeked; one that cannot, only what plays through.</summary>
    public static VideoSource FromStream(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new VideoSource(null, stream, leaveOpen);
    }
}
