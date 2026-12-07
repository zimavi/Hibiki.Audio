using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Decoding;

/// <summary>What the worker learned when it opened a source.</summary>
internal readonly record struct OpenedSource(AudioSourceInfo Info, long? Length, bool CanSeek);

/// <summary>
/// The decoder thread: opens sources, decodes them into the ring (the ring's only writer) and tells the renderer where
/// each generation starts and ends. Control asks for work with <see cref="OpenAsync"/>, <see cref="SeekAsync"/> and
/// <see cref="CloseAsync"/>; the returned task completes once the worker has done it and, for open and seek, published
/// where the generation starts. A newer request replaces one that has not been picked up yet (the older task is
/// cancelled).
/// </summary>
/// <remarks>
/// Control calls <see cref="AudioRenderer.BeginGeneration"/> before asking, so the old audio fades out while the new
/// source opens. Decoding stops when the ring is full and goes on as the renderer empties it, so a stopped output
/// device (nothing consumes) leaves the worker waiting: the engine must run the device while a generation is being
/// taken up. A read that blocks on I/O keeps the worker from seeing new requests; so does disposing.
/// </remarks>
internal sealed class DecoderWorker : IDisposable
{
    private const int ChunkFrames = 2048;
    private const int BackpressureWaitMilliseconds = 5;

    private enum Kind
    {
        Open,
        Seek,
        Close,
    }

    private sealed record Request(Kind Kind, long Generation, AudioSource? Source, long Frame)
    {
        public CancellationToken CancellationToken { get; init; }

        public TaskCompletionSource<OpenedSource> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly PcmRingBuffer _ring;
    private readonly AudioRenderer _renderer;
    private readonly AudioFormat _format;
    private readonly IAudioDecoderBackend? _backend;
    private readonly Action<long, Exception> _failed;
    private readonly float[] _buffer;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Thread _thread;
    private readonly object _gate = new();
    private Request? _pending;
    private bool _disposed;

    // The worker thread's, except where read through a Volatile.
    private IAudioDecoder? _decoder;
    private OpenedSource _opened;
    private long _generation;
    private bool _reading;
    private long _decodedFrame;
    private bool _reachedEnd;

    /// <param name="failed">
    /// Called on the worker thread with the generation and what its decoder threw while reading. The worker then stops
    /// decoding that generation; a seek may start it again. Must not block.
    /// </param>
    public DecoderWorker(
        PcmRingBuffer ring,
        AudioRenderer renderer,
        AudioFormat format,
        IAudioDecoderBackend? backend,
        Action<long, Exception> failed)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(failed);

        _ring = ring;
        _renderer = renderer;
        _format = format;
        _backend = backend;
        _failed = failed;
        _buffer = new float[ChunkFrames * format.Channels];
        _thread = new Thread(Run) { IsBackground = true, Name = "Hibiki decoder" };
        _thread.Start();
    }

    /// <summary>The source frame of the next frame to decode.</summary>
    public long DecodedFrame => Volatile.Read(ref _decodedFrame);

    /// <summary>The decoder gave the last frame of the current generation and the end is published.</summary>
    public bool ReachedEnd => Volatile.Read(ref _reachedEnd);

    /// <summary>Closes the current source (if any), opens this one and starts decoding it at <paramref name="startFrame"/>.</summary>
    /// <remarks>
    /// If this fails the old source is gone and nothing is decoded; when the source opened but could not seek to
    /// <paramref name="startFrame"/> (<see cref="NotSupportedException"/>, or the decoder threw), it stays open until
    /// the next request. Cancelling gives up on an open that has not finished: nothing is left open.
    /// </remarks>
    public Task<OpenedSource> OpenAsync(
        long generation, AudioSource source, long startFrame = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(startFrame);
        return Submit(new Request(Kind.Open, generation, source, startFrame) { CancellationToken = cancellationToken });
    }

    /// <summary>Moves the open source to <paramref name="frame"/> and starts the new generation there.</summary>
    public Task<OpenedSource> SeekAsync(long generation, long frame)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        return Submit(new Request(Kind.Seek, generation, null, frame));
    }

    /// <summary>Disposes the source and stops decoding.</summary>
    public Task CloseAsync() => Submit(new Request(Kind.Close, 0, null, 0));

    /// <summary>Stops the thread, disposing the source. Waits for a read in progress.</summary>
    public void Dispose()
    {
        Request? dropped;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            dropped = _pending;
            _pending = null;
            _wake.Set();
        }

        dropped?.Done.TrySetException(new ObjectDisposedException(nameof(DecoderWorker)));
        _thread.Join();
        _wake.Dispose();
    }

    private Task<OpenedSource> Submit(Request request)
    {
        Request? replaced;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            replaced = _pending;
            _pending = request;
            _wake.Set();
        }

        replaced?.Done.TrySetCanceled();
        return request.Done.Task;
    }

    private void Run()
    {
        while (true)
        {
            Request? request;
            lock (_gate)
            {
                if (_disposed)
                    break;

                request = _pending;
                _pending = null;
                if (request is null)
                    _wake.Reset();
            }

            if (request is not null)
                Handle(request);
            else if (!_reading || !Decode())
                _wake.Wait(_reading ? BackpressureWaitMilliseconds : Timeout.Infinite);
        }

        _reading = false;
        DisposeDecoder();
    }

    private void Handle(Request request)
    {
        try
        {
            if (request.Kind == Kind.Close)
            {
                _reading = false;
                DisposeDecoder();
                request.Done.SetResult(default);
                return;
            }

            if (request.Kind == Kind.Open)
            {
                _reading = false;
                DisposeDecoder();
                _decoder = request.Source!.Open(_backend, _format, request.CancellationToken);
                request.CancellationToken.ThrowIfCancellationRequested(); // the decoder may not have looked
                _opened = new OpenedSource(_decoder.Info, _decoder.Length, _decoder.CanSeek);
            }
            else if (_decoder is null)
            {
                throw new InvalidOperationException("No source is open.");
            }

            _reading = false;
            if (request.Kind == Kind.Seek || request.Frame != 0)
            {
                if (!_opened.CanSeek)
                    throw new NotSupportedException("The source cannot seek.");

                _decoder.Seek(request.Frame);
            }

            _generation = request.Generation;
            Volatile.Write(ref _decodedFrame, request.Frame);
            Volatile.Write(ref _reachedEnd, false);
            _renderer.PublishStart(request.Generation, _ring.WritePosition, request.Frame);
            _reading = true;
            request.Done.SetResult(_opened);
        }
        catch (Exception exception)
        {
            _reading = false;
            if (request.CancellationToken.IsCancellationRequested)
            {
                DisposeDecoder();
                exception = new OperationCanceledException(request.CancellationToken);
            }

            request.Done.SetException(exception);
        }
    }

    /// <summary>Decodes one chunk into the ring.</summary>
    /// <returns>False when the ring has no room for a chunk yet.</returns>
    private bool Decode()
    {
        var free = _ring.FreeFrames;
        if (free < Math.Min(ChunkFrames, _ring.Capacity))
            return false;

        var channels = _format.Channels;
        var wanted = Math.Min(ChunkFrames, free);

        try
        {
            var read = _decoder!.Read(_buffer.AsSpan(0, wanted * channels));
            if (read < 0 || read > wanted)
                throw new InvalidOperationException($"The decoder returned {read} frames for a request of {wanted}.");

            if (read == 0)
            {
                _reading = false;
                _renderer.PublishEnd(_generation, _ring.WritePosition);
                Volatile.Write(ref _reachedEnd, true);
                return true;
            }

            // Only this thread writes and there was room for a whole chunk, so everything fits.
            _ring.Write(_buffer.AsSpan(0, read * channels));
            Volatile.Write(ref _decodedFrame, _decodedFrame + read);
        }
        catch (Exception exception)
        {
            _reading = false;
            _failed(_generation, exception);
        }

        return true;
    }

    private void DisposeDecoder()
    {
        var decoder = _decoder;
        _decoder = null;
        try
        {
            decoder?.Dispose();
        }
        catch (Exception)
        {
            // Nothing is left to do with a source that will not close.
        }
    }
}
