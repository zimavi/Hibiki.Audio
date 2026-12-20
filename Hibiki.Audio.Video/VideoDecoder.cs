using System.Buffers;
using System.Diagnostics;
using Hibiki.Audio.Video.Interop;

namespace Hibiki.Audio.Video;

public sealed class VideoErrorEventArgs(Exception exception) : EventArgs
{
    public Exception Exception { get; } = exception;
}

/// <summary>
/// Decodes the video of a source on a thread of its own and keeps the next few pictures ready for a clock you give it, usually
/// the audio position. It follows the clock by itself: a clock that jumps (a seek, a pause with decoding stopped) is caught
/// up with by seeking in the video, so a player may call <see cref="Seek"/> to be exact and need not to be right.
/// Dispose it when done.
/// </summary>
/// <remarks>
/// <see cref="TryGetFrame"/>, <see cref="Seek"/>, <see cref="Pause"/> and <see cref="Resume"/> may be called from any thread.
/// The clock is called from the decoding thread too, so it must be safe to call from there.
/// </remarks>
public sealed unsafe class VideoDecoder : IDisposable
{
    // Further behind than this, or back by more than the second, and the decoder seeks instead of decoding on.
    private static readonly TimeSpan MaxBehind = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BackwardJump = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DropAfter = TimeSpan.FromMilliseconds(250);
    private static readonly long ResyncCooldown = Stopwatch.Frequency; // a second, so a video with sparse pictures is not sought forever
    private const int PollMilliseconds = 50;

    private readonly DecoderHandle _handle;
    private readonly StreamInput? _input;
    private readonly Func<TimeSpan> _clock;
    private readonly int _capacity;
    private readonly Thread _worker;
    private readonly bool _canDrop;

    private readonly object _lock = new();
    private readonly Queue<Decoded> _queue = new();
    private bool _paused;
    private bool _disposed;
    private bool _failed;
    private bool _seekPending;
    private TimeSpan _seekTarget;
    private TimeSpan _floor; // the furthest the clock is known to have reached since the last seek
    private int _generation;

    private VideoDecoder(DecoderHandle handle, StreamInput? input, VideoInfo info, Func<TimeSpan> clock, int capacity)
    {
        _handle = handle;
        _input = input;
        Info = info;
        _clock = clock;
        _capacity = capacity;
        _canDrop = info.FrameRate >= 1; // without a frame rate there is no telling how long a picture is shown
        _worker = new Thread(Run) { IsBackground = true, Name = "Hibiki video decoder" };
    }

    public VideoInfo Info { get; }

    /// <summary>
    /// Raised on the decoding thread when it cannot go on. Pictures already decoded can still be had. Decoding resumes at the next
    /// <see cref="Seek"/>. Do not dispose the decoder from a handler.
    /// </summary>
    public event EventHandler<VideoErrorEventArgs>? Error;

    /// <summary>Opens the video of the source and starts decoding from the start, or from where the clock is.</summary>
    /// <param name="clock">The position in the media, for example the audio engine's. Must be safe to call from any thread.</param>
    /// <exception cref="NotSupportedException">The source has no video this build can decode.</exception>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    /// <exception cref="IOException">The file or stream cannot be read. What a stream threw is the inner exception.</exception>
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; takes effect at the next read.</exception>
    public static VideoDecoder Open(VideoSource source, Func<TimeSpan> clock, VideoOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(clock);
        options ??= new VideoOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxWidth, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxHeight, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.QueueLength, 1, nameof(options));

        // The native side limits only when it has both; a side left at 0 is one that does not limit.
        var limited = options.MaxWidth > 0 || options.MaxHeight > 0;
        var result = VideoNative.Open(source, limited && options.MaxWidth == 0 ? int.MaxValue : options.MaxWidth,
            limited && options.MaxHeight == 0 ? int.MaxValue : options.MaxHeight, options, VideoNative.Flags(options), cancellationToken,
            out var handle, out var input);
        if (result != 0)
        {
            handle.Dispose();
            input?.Release(); // the stream itself stays the caller's
            throw result is NativeMethods.NoVideo or NativeMethods.NoDecoder
                ? new NotSupportedException("The source has no video this build can decode.")
                : VideoNative.Failure(result, source, input);
        }

        var decoder = new VideoDecoder(handle, input, VideoNative.Describe(handle), clock, options.QueueLength);
        decoder._worker.Start();
        return decoder;
    }

    /// <summary>
    /// The newest picture that is due at the clock's position, or null when there is none newer than the last returned. Each
    /// picture is returned once; older ones that were not asked for are dropped. Dispose the frame when done with it.
    /// </summary>
    /// <exception cref="ObjectDisposedException"/>
    public VideoFrame? TryGetFrame()
    {
        var now = _clock();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            Decoded? due = null;
            while (_queue.Count > 0 && _queue.Peek().Time <= now)
            {
                if (due is { } older)
                    ArrayPool<byte>.Shared.Return(older.Buffer);
                due = _queue.Dequeue();
            }

            if (due is not { } picture)
                return null;

            _floor = picture.Time > _floor ? picture.Time : _floor;
            Monitor.PulseAll(_lock);
            return new VideoFrame(picture.Buffer, Info.Width, Info.Height, picture.Time, picture.Duration);
        }
    }

    /// <summary>
    /// Makes the next picture the one shown at <paramref name="position"/>. Pictures decoded before are never returned after
    /// this. Set the clock to the position first or at once: a clock that disagrees is followed. While paused it takes effect on
    /// <see cref="Resume"/>.
    /// </summary>
    /// <exception cref="NotSupportedException">The source cannot seek.</exception>
    /// <exception cref="ObjectDisposedException"/>
    public void Seek(TimeSpan position)
    {
        if (!Info.CanSeek)
            throw new NotSupportedException("The source cannot seek.");

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _seekTarget = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            BeginSeek(_seekTarget);
            _seekPending = true;
            _failed = false;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Stops decoding, for when the pictures are not wanted for a while. Pictures already decoded can still be had.</summary>
    public void Pause()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _paused = true;
        }
    }

    /// <summary>Decodes again; the decoder catches up with the clock, which has gone on meanwhile.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _paused = false;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Stops decoding and closes the source. Frames handed out stay valid.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            Monitor.PulseAll(_lock);
        }

        _worker.Join();
        lock (_lock)
        {
            foreach (var picture in _queue)
                ArrayPool<byte>.Shared.Return(picture.Buffer);

            _queue.Clear();
        }

        _handle.Dispose();
        _input?.Close();
    }

    // Under the lock. Pictures decoded before are not wanted; the generation tells the worker so if it holds one.
    private int BeginSeek(TimeSpan target)
    {
        foreach (var picture in _queue)
            ArrayPool<byte>.Shared.Return(picture.Buffer);

        _queue.Clear();
        _floor = target;
        return ++_generation;
    }

    private void Run()
    {
        var stride = Info.Width * 4;
        var size = stride * Info.Height;
        var ended = false;
        var next = TimeSpan.Zero; // where the next picture to come out is expected
        var shown = Info.FrameRate > 0 ? TimeSpan.FromSeconds(1 / Info.FrameRate) : TimeSpan.FromMilliseconds(40);
        var lastResync = Stopwatch.GetTimestamp() - 2 * ResyncCooldown; // a clock that starts far on is followed at once
        var dropped = false; // pictures were thrown away since the last seek
        var delivered = false; // and none was kept

        while (true)
        {
            int generation;
            TimeSpan? seekTo;
            lock (_lock)
            {
                while (!_disposed && (_paused || (_failed && !_seekPending)))
                    Monitor.Wait(_lock);

                if (_disposed)
                    return;

                seekTo = _seekPending ? _seekTarget : null;
                _seekPending = false;
                generation = _generation;
            }

            try
            {
                var now = _clock();
                if (seekTo is null && Info.CanSeek)
                {
                    var behind = !ended && now - next > MaxBehind && Stopwatch.GetTimestamp() - lastResync > ResyncCooldown;
                    lock (_lock)
                    {
                        if (!_seekPending && (behind || now < _floor - BackwardJump))
                        {
                            seekTo = now < TimeSpan.Zero ? TimeSpan.Zero : now;
                            generation = BeginSeek(seekTo.Value);
                        }
                    }
                }

                if (seekTo is { } target)
                {
                    lastResync = Stopwatch.GetTimestamp();
                    var result = _handle.Api.Seek(_handle, VideoNative.ToMicroseconds(target));
                    if (result != 0)
                    {
                        Fail(result, "seek");
                        continue;
                    }

                    ended = false;
                    dropped = false;
                    delivered = false;
                    next = target;
                }

                lock (_lock)
                {
                    if (generation != _generation)
                        continue;

                    if (ended || _queue.Count >= _capacity)
                    {
                        Monitor.Wait(_lock, PollMilliseconds);
                        continue;
                    }
                }

                // A picture that will be over before the clock gets there is decoded and thrown away, which costs less.
                var drop = _canDrop && !ended && now - (next + shown) > DropAfter;
                var buffer = drop ? null : ArrayPool<byte>.Shared.Rent(size);
                int read;
                long time, duration;
                int got;
                fixed (byte* pixels = buffer)
                    read = _handle.Api.Read(_handle, pixels, stride, out time, out duration, out got);

                if (read != 0 || got == 0)
                {
                    if (buffer is not null)
                        ArrayPool<byte>.Shared.Return(buffer);

                    if (read != 0)
                    {
                        Fail(read, "read");
                    }
                    else
                    {
                        ended = true;
                        if (dropped && !delivered && Info.CanSeek)
                        {
                            // Everything was thrown away on the way to the end, the last picture too: a seek past the end gives it.
                            lock (_lock)
                            {
                                if (generation == _generation && !_seekPending)
                                {
                                    _seekTarget = now;
                                    BeginSeek(now);
                                    _seekPending = true;
                                }
                            }
                        }
                    }

                    continue;
                }

                var start = VideoNative.FromMicroseconds(time);
                var length = VideoNative.FromMicroseconds(duration);
                if (length > TimeSpan.Zero)
                    shown = length;

                next = start + shown;
                if (buffer is null)
                {
                    dropped = true;
                    continue;
                }

                lock (_lock)
                {
                    if (generation == _generation && !_disposed)
                    {
                        _queue.Enqueue(new Decoded(buffer, start, length));
                        delivered = true;
                        continue;
                    }
                }

                ArrayPool<byte>.Shared.Return(buffer);
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }
    }

    private void Fail(int result, string what)
        => Fail(new IOException($"Could not {what} the video: {NativeMethods.ErrorMessage(result)} (FFmpeg {result}).", _input?.Failure));

    private void Fail(Exception exception)
    {
        lock (_lock)
            _failed = true;

        Error?.Invoke(this, new VideoErrorEventArgs(exception));
    }

    private readonly record struct Decoded(byte[] Buffer, TimeSpan Time, TimeSpan Duration);
}
