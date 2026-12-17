using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg.Interop;

namespace Hibiki.Audio.FFmpeg;

/// <summary>
/// Decodes files and streams with Hibiki's own build of FFmpeg: WAV, AIFF, FLAC, MP3, AAC/M4A, ALAC, Ogg Vorbis, Opus, WMA, APE,
/// WavPack, Musepack, TTA and DSD. Needs the native <c>hibiki_ffmpeg</c> library and the FFmpeg libraries beside it,
/// found under <c>runtimes/&lt;rid&gt;/native</c>.
/// </summary>
public sealed class FFmpegDecoderBackend : IAudioDecoderBackend
{
    private const int NoSuchFile = -2; // AVERROR(ENOENT), the same on every system supported

    private FFmpegDecoderBackend()
    {
    }

    /// <summary>Loads the native libraries.</summary>
    /// <exception cref="AudioBackendException">They are missing or do not match.</exception>
    public static FFmpegDecoderBackend Create()
    {
        try
        {
            var abi = NativeMethods.GetAbiVersion();
            if (abi != NativeMethods.AbiVersion)
                throw new AudioBackendException(
                    $"The native library {NativeMethods.Library} has interface version {abi}, but this build of Hibiki.Audio.FFmpeg needs {NativeMethods.AbiVersion}.");

            return new FFmpegDecoderBackend();
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new AudioBackendException(
                $"The native library {NativeMethods.Library} could not be loaded. It belongs in runtimes/{NativeMethods.RuntimeFolder}/native next to the application, with the FFmpeg libraries; scripts/build-ffmpeg.sh builds them.",
                exception);
        }
    }

    /// <summary>Whether this build of FFmpeg decodes a codec, by FFmpeg's name for it, such as "aac" or "eac3".</summary>
    public bool CanDecode(string codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        return NativeMethods.HasDecoder(codec) != 0;
    }

    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    /// <exception cref="IOException">
    /// The file or stream cannot be read or is not audio FFmpeg understands. What a stream threw is the inner exception.
    /// </exception>
    /// <exception cref="NotSupportedException">The source is neither a file nor a stream.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; takes effect at the next read.</exception>
    public unsafe IAudioDecoder Open(AudioSource source, AudioFormat format, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.SampleRate, nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.Channels, nameof(format));
        cancellationToken.ThrowIfCancellationRequested();

        // The native side watches this while it opens. Disposing the registration waits out a write in progress.
        var cancel = stackalloc int[1];
        var address = (nint)cancel;
        using var registration = cancellationToken.Register(() => Volatile.Write(ref *(int*)address, 1));

        if (source.Stream is { } stream)
            return OpenStream(stream, source.LeaveOpen, format, cancel, cancellationToken);

        if (source.Path is not { } path)
            throw new NotSupportedException("The FFmpeg backend decodes files and streams only.");

        var result = NativeMethods.OpenFile(path, format.SampleRate, format.Channels, cancel, out var handle);
        ThrowIfCancelled(handle, cancellationToken);
        if (result == 0)
            return new FFmpegDecoder(handle, format.Channels);

        handle.Dispose();
        var message = $"Could not open '{path}': {NativeMethods.ErrorMessage(result)} (FFmpeg {result}).";
        throw result == NoSuchFile ? new FileNotFoundException(message, path) : new IOException(message);
    }

    // Whether or not the open got through, it is not wanted any more.
    private static void ThrowIfCancelled(DecoderHandle handle, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
            return;

        handle.Dispose();
        throw new OperationCanceledException(cancellationToken);
    }

    private static unsafe FFmpegDecoder OpenStream(
        Stream stream, bool leaveOpen, AudioFormat format, int* cancel, CancellationToken cancellationToken)
    {
        var input = new StreamInput(stream, leaveOpen);
        try
        {
            var native = input.Describe();
            var result = NativeMethods.OpenStream(&native, format.SampleRate, format.Channels, cancel, out var handle);
            ThrowIfCancelled(handle, cancellationToken);
            if (result == 0)
                return new FFmpegDecoder(handle, format.Channels, input);

            handle.Dispose();
            var hint = stream.CanSeek ? "" : " Some files need a stream that can seek, such as Musepack and an .m4a with its index at the end.";
            throw new IOException(
                $"Could not open the stream: {NativeMethods.ErrorMessage(result)} (FFmpeg {result}).{hint}", input.Failure);
        }
        catch
        {
            input.Release(); // the stream itself stays the caller's
            throw;
        }
    }
}
