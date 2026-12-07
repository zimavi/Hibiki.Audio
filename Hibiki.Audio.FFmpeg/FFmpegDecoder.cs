using System.Text;
using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg.Interop;

namespace Hibiki.Audio.FFmpeg;

internal sealed unsafe class FFmpegDecoder : IAudioDecoder
{
    private readonly DecoderHandle _handle;
    private readonly int _channels;
    private readonly StreamInput? _stream;

    public FFmpegDecoder(DecoderHandle handle, int channels, StreamInput? stream = null)
    {
        _handle = handle;
        _channels = channels;
        _stream = stream;

        NativeMethods.GetInfo(handle, out var info);
        var codec = new ReadOnlySpan<byte>(info.Codec, NativeMethods.CodecCapacity);
        Info = new AudioSourceInfo(
            Encoding.UTF8.GetString(codec[..Math.Max(0, codec.IndexOf((byte)0))]),
            info.SampleRate,
            info.Channels,
            info.BitsPerSample > 0 ? info.BitsPerSample : null,
            info.BitRate > 0 ? info.BitRate : null);
        Length = info.Length >= 0 ? info.Length : null;
        CanSeek = info.CanSeek != 0;
    }

    public AudioSourceInfo Info { get; }

    /// <summary>What the container says, which for some files is an estimate.</summary>
    public long? Length { get; }

    public bool CanSeek { get; }

    public int Read(Span<float> destination)
    {
        fixed (float* output = destination)
        {
            // A closed handle makes the call throw ObjectDisposedException.
            var result = NativeMethods.Read(_handle, output, destination.Length / _channels, out var read);
            return result == 0 ? read : throw Failure("decode", result);
        }
    }

    public void Seek(long frame)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        if (!CanSeek)
            throw new NotSupportedException("The source cannot seek.");

        var result = NativeMethods.Seek(_handle, frame);
        if (result != 0)
            throw Failure("seek", result);
    }

    public void Dispose()
    {
        // The native side first: it reads through the stream's handle.
        _handle.Dispose();
        _stream?.Close();
    }

    private IOException Failure(string action, int result) =>
        new($"Could not {action}: {NativeMethods.ErrorMessage(result)} (FFmpeg {result}).", _stream?.Failure);
}
