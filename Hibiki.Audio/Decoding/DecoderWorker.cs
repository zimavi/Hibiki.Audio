using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Decoding;

/// <summary>What the worker learned when it opened a source.</summary>
internal readonly record struct OpenedSource(AudioSourceInfo Info, long? Length, bool CanSeek);

/// <summary>A source being played or waiting to be, with the number its owner knows it by.</summary>
internal sealed record DecoderTrack(long Id, IAudioDecoder Decoder, OpenedSource Opened, AudioSource Source)
{
    /// <summary>For a next track: how long it is to fade in over the end of the one before; 0 to follow it.</summary>
    public long FadeFrames { get; init; }

    /// <summary>The gain the last frame read was given, which a change of the source's ramps from.</summary>
    public float Gain { get; set; } = Source.Gain;

    public static DecoderTrack Create(long id, IAudioDecoder decoder, AudioSource source, long fadeFrames = 0) =>
        new(id, decoder, new OpenedSource(decoder.Info, decoder.Length, decoder.CanSeek), source) { FadeFrames = fadeFrames };
}

/// <summary>
/// The decoder thread: opens sources, decodes them into the ring (the ring's only writer) and tells the renderer where
/// each generation starts and ends. Control asks for work with the methods here; the returned task completes once the
/// worker has done it and, for open and seek, published where the generation starts. A newer request replaces one that
/// has not been picked up yet (the older task is cancelled).
/// </summary>
/// <remarks>
/// <para>
/// Control calls <see cref="AudioRenderer.BeginGeneration"/> before asking, so the old audio fades out while the new
/// source opens. Decoding stops when the ring is full and goes on as the renderer empties it, so a stopped output
/// device (nothing consumes) leaves the worker waiting: the engine must run the device while a generation is being
/// taken up. A read that blocks on I/O keeps the worker from seeing new requests; so does disposing.
/// </para>
/// <para>
/// With a next track given to <see cref="SetNextAsync"/>, its audio is written straight after the current one's, or,
/// cross-fading, mixed with the end of it. Either way the renderer is told where the next one begins, and the track
/// that was current is kept open until the renderer has got there, so that it can still be sought in.
/// </para>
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
        SetNext,
        StartNext,
    }

    private sealed record Request(Kind Kind, long Generation, long Frame)
    {
        public AudioSource? Source { get; init; }

        /// <summary>The track to open or seek in.</summary>
        public long Track { get; init; }

        public DecoderTrack? Next { get; init; }

        public CancellationToken CancellationToken { get; init; }

        public TaskCompletionSource<OpenedSource> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly PcmRingBuffer _ring;
    private readonly AudioRenderer _renderer;
    private readonly AudioFormat _format;
    private readonly IAudioDecoderBackend? _backend;
    private readonly Action<long, Exception> _failed;
    private readonly Action<long, Exception>? _nextFailed;
    private readonly float[] _buffer;
    private readonly float[] _outgoing; // of the track being faded out
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Thread _thread;
    private readonly object _gate = new();
    private Request? _pending;
    private bool _disposed;

    // The worker thread's, except where read through a Volatile.
    private DecoderTrack? _current; // the one being decoded
    private DecoderTrack? _next; // to follow it
    private DecoderTrack? _previous; // _current follows on from it, but it is still being heard, or faded out
    private long _boundary; // the ring position where _current begins, while there is a _previous
    private long _boundaryFrame; // and the frame of _previous that it begins at
    private bool _overlapped; // _current began over the end of _previous, which therefore had not finished
    private long _fadeLength; // of the cross-fade being decoded; 0 when none is
    private long _faded; // how much of it is decoded
    private bool _dropCurrent; // _current follows on too late to be taken back, but is no longer wanted again
    private bool _finished; // _current has given its last frame
    private long _generation;
    private bool _reading;
    private long _decodedFrame;
    private long _decodedTrack;
    private bool _reachedEnd;
    private bool _hasNext;

    /// <param name="failed">
    /// Called on the worker thread with the generation and what its decoder threw while reading. The worker then stops
    /// decoding that generation; a seek may start it again. Must not block.
    /// </param>
    /// <param name="nextFailed">
    /// Called likewise with a next track that gave nothing when its turn came. It is dropped, and the current one ends
    /// as if there had been none.
    /// </param>
    public DecoderWorker(
        PcmRingBuffer ring,
        AudioRenderer renderer,
        AudioFormat format,
        IAudioDecoderBackend? backend,
        Action<long, Exception> failed,
        Action<long, Exception>? nextFailed = null)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(failed);

        _ring = ring;
        _renderer = renderer;
        _format = format;
        _backend = backend;
        _failed = failed;
        _nextFailed = nextFailed;
        _buffer = new float[ChunkFrames * format.Channels];
        _outgoing = new float[_buffer.Length];
        _thread = new Thread(Run) { IsBackground = true, Name = "Hibiki decoder" };
        _thread.Start();
    }

    /// <summary>The source frame of the next frame to decode, in <see cref="DecodedTrack"/>.</summary>
    public long DecodedFrame => Volatile.Read(ref _decodedFrame);

    public long DecodedTrack => Volatile.Read(ref _decodedTrack);

    /// <summary>The decoder gave the last frame of the current generation and the end is published.</summary>
    public bool ReachedEnd => Volatile.Read(ref _reachedEnd);

    /// <summary>A next track is waiting to be decoded.</summary>
    public bool HasNext => Volatile.Read(ref _hasNext);

    /// <summary>Closes the current source (if any), opens this one and starts decoding it at <paramref name="startFrame"/>.</summary>
    /// <remarks>
    /// If this fails the old source is gone and nothing is decoded; when the source opened but could not seek to
    /// <paramref name="startFrame"/> (<see cref="NotSupportedException"/>, or the decoder threw), it stays open until
    /// the next request. Cancelling gives up on an open that has not finished: nothing is left open.
    /// </remarks>
    public Task<OpenedSource> OpenAsync(
        long generation, AudioSource source, long startFrame = 0, CancellationToken cancellationToken = default,
        long track = 0)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(startFrame);
        return Submit(new Request(Kind.Open, generation, startFrame)
        {
            Source = source,
            Track = track,
            CancellationToken = cancellationToken,
        });
    }

    /// <summary>Moves a track to <paramref name="frame"/> and starts the new generation there.</summary>
    /// <param name="track">
    /// The track being heard: the one being decoded, or the one before it if decoding has run ahead into the next.
    /// </param>
    public Task<OpenedSource> SeekAsync(long generation, long frame, long track = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        return Submit(new Request(Kind.Seek, generation, frame) { Track = track });
    }

    /// <summary>Closes the source. Nothing more is written to the ring.</summary>
    public Task CloseAsync() => Submit(new Request(Kind.Close, 0, 0));

    /// <summary>
    /// What is to follow the current track, in place of what was to before; null for nothing. The worker owns it from
    /// here. Audio of the old one that the renderer has already begun to take cannot be taken back: that one is played,
    /// and this one follows it.
    /// </summary>
    public Task SetNextAsync(DecoderTrack? next) => Submit(new Request(Kind.SetNext, 0, 0) { Next = next });

    /// <summary>
    /// For when the audio ended before the next track could follow on: makes it the current one and starts a new
    /// generation with it.
    /// </summary>
    public Task<OpenedSource> StartNextAsync(long generation) => Submit(new Request(Kind.StartNext, generation, 0));

    /// <summary>Stops the thread, disposing the decoder on it. Waits for a read in progress.</summary>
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

        if (dropped is not null)
        {
            Discard(dropped.Next);
            dropped.Done.TrySetException(new ObjectDisposedException(nameof(DecoderWorker)));
        }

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

        if (replaced is not null)
        {
            Discard(replaced.Next);
            replaced.Done.TrySetCanceled();
        }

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

            Settle();
            if (request is not null)
                Handle(request);
            else if (!_reading || !Decode())
                _wake.Wait(_reading || _previous is not null ? BackpressureWaitMilliseconds : Timeout.Infinite);
        }

        _reading = false;
        DisposeAll();
    }

    /// <summary>Lets go of the previous track once the renderer has got past it.</summary>
    private void Settle()
    {
        if (_previous is null || _fadeLength > 0)
            return;

        var (generation, _, track) = _renderer.TrackPosition;
        if (generation == _generation && track == _current!.Id)
            DropPrevious();
    }

    private void Handle(Request request)
    {
        try
        {
            switch (request.Kind)
            {
                case Kind.Close:
                    _reading = false;
                    DisposeAll();
                    request.Done.SetResult(default);
                    return;

                case Kind.SetNext:
                    SetNext(request.Next);
                    request.Done.SetResult(default);
                    return;

                case Kind.Open:
                    _reading = false;
                    DisposeAll();
                    var decoder = request.Source!.Open(_backend, _format, request.CancellationToken);
                    try
                    {
                        request.CancellationToken.ThrowIfCancellationRequested(); // the decoder may not have looked
                        _current = DecoderTrack.Create(request.Track, decoder, request.Source);
                    }
                    catch
                    {
                        decoder.Dispose();
                        throw;
                    }

                    break;

                case Kind.StartNext:
                    var next = _next ?? throw new InvalidOperationException("There is no next source.");
                    Next = null;
                    _reading = false;
                    DisposeAll();
                    _current = next;
                    break;

                default:
                    if (_current is null)
                        throw new InvalidOperationException("No source is open.");

                    if (_previous is not null)
                    {
                        if (_previous.Id == request.Track)
                            GoBack();
                        else
                            DropPrevious();
                    }

                    break;
            }

            _reading = false;
            if (request.Kind == Kind.Seek || request.Frame != 0)
            {
                if (!_current.Opened.CanSeek)
                    throw new NotSupportedException("The source cannot seek.");

                _current.Decoder.Seek(request.Frame);
            }

            _generation = request.Generation;
            _finished = false;
            Volatile.Write(ref _decodedTrack, _current.Id);
            Volatile.Write(ref _decodedFrame, request.Frame);
            Volatile.Write(ref _reachedEnd, false);
            _renderer.PublishStart(request.Generation, _ring.WritePosition, request.Frame, _current.Id);
            _reading = true;
            request.Done.SetResult(_current.Opened);
        }
        catch (Exception exception)
        {
            _reading = false;
            if (request.CancellationToken.IsCancellationRequested)
            {
                DisposeAll();
                exception = new OperationCanceledException(request.CancellationToken);
            }

            request.Done.SetException(exception);
        }
    }

    private void SetNext(DecoderTrack? next)
    {
        Discard(_next);
        Next = next;

        if (_current is null)
        {
            Discard(_next);
            Next = null;
        }
        else if (_previous is not null)
        {
            // The old next is in the ring already, behind what is still being heard.
            if (_renderer.TryCut(_boundary))
            {
                Discard(_current);
                _current = _previous;
                _previous = null;
                _fadeLength = 0;
                Volatile.Write(ref _decodedTrack, _current.Id);
                Volatile.Write(ref _decodedFrame, _boundaryFrame);

                // One that was being faded over had not finished: it goes on from where the fade began.
                _finished = !_overlapped;
                if (_overlapped)
                    Rewind(_current, _boundaryFrame);
                else
                    Resume();
            }
            else
            {
                _dropCurrent = true;
            }
        }
        else if (_finished && _next is not null && _renderer.TryRetractEnd())
        {
            Resume();
        }
    }

    private DecoderTrack? Next
    {
        get => _next;
        set
        {
            _next = value;
            Volatile.Write(ref _hasNext, value is not null);
        }
    }

    private void Rewind(DecoderTrack track, long frame)
    {
        try
        {
            track.Decoder.Seek(frame);
            Resume();
        }
        catch (Exception exception)
        {
            _reading = false;
            _failed(_generation, exception);
        }
    }

    // Has Decode look again at what follows the finished track.
    private void Resume()
    {
        Volatile.Write(ref _reachedEnd, false);
        _reading = true;
    }

    /// <summary>For a seek in the previous track: the one that followed it waits its turn again, from its start.</summary>
    private void GoBack()
    {
        var following = _current!;
        _current = _previous;
        _previous = null;
        _fadeLength = 0;

        if (_dropCurrent || _next is not null)
        {
            Discard(following);
            return;
        }

        try
        {
            // One that cannot seek goes on from where it is, short of what was in the ring.
            if (following.Opened.CanSeek)
                following.Decoder.Seek(0);

            Next = following;
        }
        catch (Exception exception)
        {
            Discard(following);
            _nextFailed?.Invoke(following.Id, exception);
        }
    }

    /// <summary>Decodes one chunk into the ring.</summary>
    /// <returns>False when the ring has no room for a chunk yet.</returns>
    private bool Decode()
    {
        var free = _ring.FreeFrames;
        if (free < Math.Min(ChunkFrames, _ring.Capacity))
            return false;

        var wanted = Math.Min(ChunkFrames, free);

        try
        {
            if (!_finished)
            {
                var (until, overlap) = FadeAhead();
                if (overlap > 0)
                {
                    if (until == 0)
                    {
                        FollowOn(wanted, overlap);
                        return true;
                    }

                    wanted = (int)Math.Min(wanted, until);
                }

                var read = Read(_current!, _buffer.AsSpan(0, wanted * _format.Channels));
                if (read > 0)
                {
                    CrossFade(read);
                    Write(read);
                    return true;
                }

                _finished = true;
                _fadeLength = 0;
            }

            // Only one track at a time can be on its way: a next one that has to wait ends the audio instead, and
            // is started afresh.
            if (_next is not null && _previous is null)
            {
                FollowOn(wanted, overlap: 0);
                return true;
            }

            End();
        }
        catch (Exception exception)
        {
            _reading = false;
            _failed(_generation, exception);
        }

        return true;
    }

    // How many frames of the current track are left before the next is to start over its end, and how long the two are
    // to overlap; an overlap of 0 when they are not to. Never more than half of either, so that each is heard alone.
    private (long Until, long Overlap) FadeAhead()
    {
        if (_next is not { FadeFrames: > 0 } next || _previous is not null
            || _current!.Opened is not { CanSeek: true, Length: { } length })
        {
            return default;
        }

        var overlap = Math.Min(next.FadeFrames, Math.Min(length, next.Opened.Length ?? long.MaxValue) / 2);
        overlap = Math.Clamp(length - _decodedFrame, 0, overlap); // asked for late: over what is left
        return (length - overlap - _decodedFrame, overlap);
    }

    // Brings what _buffer holds of the track that followed on in, and mixes the end of the one before it out over it.
    // Equal power, so that the loudness holds through the change.
    private void CrossFade(int frames)
    {
        if (_fadeLength == 0)
            return;

        var channels = _format.Channels;
        var count = (int)Math.Min(frames, _fadeLength - _faded);
        var outgoing = _outgoing.AsSpan(0, count * channels);
        var read = 0;
        try
        {
            int got;
            while (read < count && (got = Read(_previous!, outgoing[(read * channels)..])) > 0)
                read += got;
        }
        catch (Exception)
        {
            // The one on its way out is not worth stopping for.
        }

        outgoing[(read * channels)..].Clear(); // it ended sooner than its length said

        for (var frame = 0; frame < count; frame++)
        {
            var (rise, fall) = Math.SinCos((double)(_faded + frame) / _fadeLength * (Math.PI / 2));
            for (var i = frame * channels; i < (frame + 1) * channels; i++)
                _buffer[i] = (float)(_buffer[i] * rise + outgoing[i] * fall);
        }

        _faded += count;
        if (_faded == _fadeLength)
            _fadeLength = 0;
    }

    private void FollowOn(int wanted, long overlap)
    {
        var next = _next!;
        Next = null;

        int read;
        try
        {
            read = Read(next, _buffer.AsSpan(0, wanted * _format.Channels));
            if (read == 0)
                throw new IOException("The next source holds no audio.");
        }
        catch (Exception exception)
        {
            Discard(next);
            _nextFailed?.Invoke(next.Id, exception);
            if (overlap == 0)
                End(); // one that was only to be faded over plays on

            return;
        }

        // Where the next begins: for a finished track, its length as far as the audio goes.
        _boundary = _ring.WritePosition;
        _boundaryFrame = _decodedFrame;
        _renderer.PublishBoundary(_generation, _boundaryFrame, next.Id);
        _previous = _current;
        _current = next;
        _dropCurrent = false;
        _finished = false;
        _overlapped = overlap > 0;
        _fadeLength = overlap;
        _faded = 0;
        Volatile.Write(ref _decodedTrack, next.Id);
        Volatile.Write(ref _decodedFrame, 0);
        CrossFade(read);
        Write(read);
    }

    private void End()
    {
        _reading = false;
        _renderer.PublishEnd(_generation, _ring.WritePosition);
        Volatile.Write(ref _reachedEnd, true);
    }

    private int Read(DecoderTrack track, Span<float> samples)
    {
        var wanted = samples.Length / _format.Channels;
        var read = track.Decoder.Read(samples);
        if (read < 0 || read > wanted)
            throw new InvalidOperationException($"The decoder returned {read} frames for a request of {wanted}.");

        ApplyGain(track, samples[..(read * _format.Channels)]);
        return read;
    }

    // A change is spread over the chunk so that it does not click.
    private void ApplyGain(DecoderTrack track, Span<float> samples)
    {
        var from = track.Gain;
        var to = track.Source.Gain;
        if ((from == 1 && to == 1) || samples.IsEmpty)
            return;

        var channels = _format.Channels;
        var step = (to - from) / (samples.Length / channels);
        for (var frame = 0; frame < samples.Length / channels; frame++)
        {
            var gain = from + step * (frame + 1);
            foreach (ref var sample in samples.Slice(frame * channels, channels))
                sample *= gain;
        }

        track.Gain = to;
    }

    // Only this thread writes and there was room for a whole chunk, so everything fits.
    private void Write(int frames)
    {
        _ring.Write(_buffer.AsSpan(0, frames * _format.Channels));
        Volatile.Write(ref _decodedFrame, _decodedFrame + frames);
    }

    private void DropPrevious()
    {
        Discard(_previous);
        _previous = null;
        _fadeLength = 0;
    }

    private void DisposeAll()
    {
        DropPrevious();
        Discard(_current);
        Discard(_next);
        _current = null;
        Next = null;
    }

    private static void Discard(DecoderTrack? track)
    {
        try
        {
            track?.Decoder.Dispose();
        }
        catch (Exception)
        {
            // Nothing is left to do with a source that will not close.
        }
    }
}
