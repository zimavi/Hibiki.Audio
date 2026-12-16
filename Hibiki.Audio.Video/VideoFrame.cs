using System.Buffers;

namespace Hibiki.Audio.Video;

/// <summary>
/// One picture, B G R A with A always 255, <see cref="Height"/> rows of <see cref="Stride"/> bytes. The memory is leased from
/// a pool: dispose the frame when it is drawn or not wanted. It stays valid after the decoder is disposed.
/// </summary>
public sealed class VideoFrame : IDisposable
{
    private byte[]? _buffer;

    internal VideoFrame(byte[] buffer, int width, int height, TimeSpan time, TimeSpan duration)
    {
        _buffer = buffer;
        Width = width;
        Height = height;
        Time = time;
        Duration = duration;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride => Width * 4;

    /// <summary>When the picture is first shown, from the start of the media.</summary>
    public TimeSpan Time { get; }

    /// <summary>How long it is shown; zero when unknown.</summary>
    public TimeSpan Duration { get; }

    /// <exception cref="ObjectDisposedException"/>
    public ReadOnlySpan<byte> Pixels
        => _buffer is { } buffer ? buffer.AsSpan(0, Stride * Height) : throw new ObjectDisposedException(nameof(VideoFrame));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _buffer, null) is { } buffer)
            ArrayPool<byte>.Shared.Return(buffer);
    }
}
