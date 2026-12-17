using System.Runtime.InteropServices;
using Hibiki.Audio.Video.Interop;

namespace Hibiki.Audio.Video;

/// <summary>What the probe and the decoder share: loading the library and opening a source.</summary>
internal static unsafe class VideoNative
{
    public static void EnsureLoaded()
    {
        try
        {
            var abi = NativeMethods.GetAbiVersion();
            if (abi != NativeMethods.AbiVersion)
                throw new VideoException(
                    $"The native library {NativeMethods.Library} has interface version {abi}, but this build of Hibiki.Audio.Video needs {NativeMethods.AbiVersion}.");
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new VideoException(
                $"The native library {NativeMethods.Library} could not be loaded. It belongs in runtimes/{NativeMethods.RuntimeFolder}/native next to the application, with the FFmpeg libraries; scripts/build-ffmpeg-video.sh builds them.",
                exception);
        }
    }

    /// <summary>
    /// Opens the source and returns FFmpeg's result; on 0 the handle is live. A stream source comes with its input, which the
    /// caller must Release or Close after closing the handle.
    /// </summary>
    public static int Open(VideoSource source, int maxWidth, int maxHeight, int flags, CancellationToken cancellationToken,
        out DecoderHandle handle, out StreamInput? input)
    {
        EnsureLoaded();
        cancellationToken.ThrowIfCancellationRequested();

        // The native side watches this while it opens. Disposing the registration waits out a write in progress.
        var cancel = stackalloc int[1];
        var address = (nint)cancel;
        using var registration = cancellationToken.Register(() => Volatile.Write(ref *(int*)address, 1));

        input = null;
        int result;
        if (source.Stream is { } stream)
        {
            input = new StreamInput(stream, source.LeaveOpen);
            var native = input.Describe();
            result = NativeMethods.OpenStream(&native, maxWidth, maxHeight, flags, cancel, out handle);
        }
        else
        {
            result = NativeMethods.OpenFile(source.Path!, maxWidth, maxHeight, flags, cancel, out handle);
        }

        // Whether or not the open got through, it is not wanted any more.
        if (cancellationToken.IsCancellationRequested)
        {
            handle.Dispose();
            input?.Release();
            throw new OperationCanceledException(cancellationToken);
        }

        return result;
    }

    public static int Flags(VideoOptions options)
        => (options.HardwareDecoding ? NativeMethods.Hardware : 0) | (options.SystemCodecs ? NativeMethods.SystemCodecs : 0);

    public static Exception Failure(int result, VideoSource source, StreamInput? input)
    {
        var what = source.Path is { } path ? $"'{path}'" : "the stream";
        var message = $"Could not open {what}: {NativeMethods.ErrorMessage(result)} (FFmpeg {result}).";
        return result == NativeMethods.NoSuchFile && source.Path is { } missing
            ? new FileNotFoundException(message, missing)
            : new IOException(message, input?.Failure);
    }

    public static VideoInfo Describe(DecoderHandle handle)
    {
        NativeMethods.GetInfo(handle, out var native);
        var codec = Marshal.PtrToStringUTF8((nint)native.Codec) ?? "";
        return new VideoInfo(
            codec,
            native.Width,
            native.Height,
            native.SourceWidth,
            native.SourceHeight,
            native.PixelAspectDen > 0 && native.PixelAspectNum > 0 ? (double)native.PixelAspectNum / native.PixelAspectDen : 1,
            native.FrameRateDen > 0 ? (double)native.FrameRateNum / native.FrameRateDen : 0,
            native.Duration >= 0 ? FromMicroseconds(native.Duration) : null,
            native.CanSeek != 0,
            native.BitRate,
            native.Hardware != 0);
    }

    public static TimeSpan FromMicroseconds(long microseconds) => TimeSpan.FromTicks(microseconds * (TimeSpan.TicksPerMillisecond / 1000));

    public static long ToMicroseconds(TimeSpan time) => time.Ticks / (TimeSpan.TicksPerMillisecond / 1000);
}
