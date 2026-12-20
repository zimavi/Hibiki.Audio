using System.Runtime.InteropServices;
using Hibiki.Audio.Video.Interop;

namespace Hibiki.Audio.Video;

/// <summary>What the probe and the decoder share: loading the library and opening a source.</summary>
internal static unsafe class VideoNative
{
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    public static void EnsureLoaded() => _ = VideoApi.Bundled;

    /// <summary>
    /// Opens the source and returns FFmpeg's result; on 0 the handle is live. A stream source comes with its input, which the
    /// caller must Release or Close after closing the handle. Hibiki's own FFmpeg is tried first; a video it cannot decode
    /// goes to the user's (a source with no video at all does not: that would load a whole FFmpeg for nothing), when the options ask for one and the source can go back to its start.
    /// </summary>
    public static int Open(VideoSource source, int maxWidth, int maxHeight, VideoOptions options, int flags,
        CancellationToken cancellationToken, out DecoderHandle handle, out StreamInput? input)
    {
        var start = source.Stream is { CanSeek: true } seekable ? seekable.Position : 0;
        var result = Open(VideoApi.Bundled, source, maxWidth, maxHeight, flags, cancellationToken, out handle, out input);
        if (result != NativeMethods.NoDecoder || source.Stream is { CanSeek: false } || ExternalFFmpeg.For(options) is not { } user)
            return result;

        handle.Dispose();
        input?.Release();
        if (source.Stream is { } stream)
            stream.Position = start;

        return Open(user, source, maxWidth, maxHeight, flags, cancellationToken, out handle, out input);
    }

    private static unsafe int Open(VideoApi api, VideoSource source, int maxWidth, int maxHeight, int flags,
        CancellationToken cancellationToken, out DecoderHandle handle, out StreamInput? input)
    {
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
            result = api.OpenStream(&native, maxWidth, maxHeight, flags, cancel, out handle);
        }
        else
        {
            result = api.OpenFile(source.Path!, maxWidth, maxHeight, flags, cancel, out handle);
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
        => (options.HardwareDecoding ? NativeMethods.Hardware : 0) | SystemFlag(options);

    // A picked folder stands in place of the system's codecs: the two are not asked for together.
    public static int SystemFlag(VideoOptions options)
        => options.SystemCodecs && options.FFmpegFolder is null ? NativeMethods.SystemCodecs : 0;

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
        var native = handle.Api.GetInfo(handle);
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
