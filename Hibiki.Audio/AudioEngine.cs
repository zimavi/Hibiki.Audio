using System.Threading.Channels;
using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Decoding;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio;

public enum AudioEngineState
{
    /// <summary>Nothing is open. The state of a new engine, and after <see cref="AudioEngine.CloseAsync"/>.</summary>
    Closed = 0,

    /// <summary>A source is open and silent, at the start or at a position set by a seek.</summary>
    Stopped = 1,

    Playing = 2,

    Paused = 3,

    /// <summary>The source played to its end and the last sound has left the output.</summary>
    Ended = 4,

    /// <summary>The source or the output failed. Left only by <see cref="AudioEngine.OpenAsync"/> or <see cref="AudioEngine.CloseAsync"/>.</summary>
    Faulted = 5,
}

public sealed class AudioStateChangedEventArgs(AudioEngineState previous, AudioEngineState current) : EventArgs
{
    public AudioEngineState Previous { get; } = previous;

    public AudioEngineState Current { get; } = current;
}

public sealed class AudioErrorEventArgs(Exception exception) : EventArgs
{
    public Exception Exception { get; } = exception;
}

/// <summary>
/// Plays one source at a time: decodes it on a thread of its own into a ring, runs it through the DSP pipeline and a
/// safety stage in the output device's callback. Build one with <see cref="AudioEngineBuilder"/>.
/// </summary>
/// <remarks>
/// Commands run one at a time, in the order they are called. An invalid command (playing with nothing open, anything
/// but open or close when faulted) throws <see cref="InvalidOperationException"/>; asking for what already is, such as
/// playing while playing, does nothing. Events are raised one after another on a thread of the engine's own, so a
/// handler may call the engine; a handler that throws is ignored. The output device runs only while something is, or
/// is about to be, heard.
/// </remarks>
public sealed class AudioEngine : IAsyncDisposable
{
    private sealed record Loaded(AudioSourceInfo Info, long? Length, bool CanSeek);

    private sealed record WorkerFailure(long Generation, Exception Exception);

    private static readonly TimeSpan MonitorInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan FadeOutWait = TimeSpan.FromMilliseconds(100);

    private readonly AudioFormat _format;
    private readonly IAudioOutputBackend _output;
    private readonly IAudioOutputDevice _device;
    private readonly PcmRingBuffer _ring;
    private readonly AudioPipeline _pipeline;
    private readonly OutputSafetyStage _safety;
    private readonly AudioRenderer _renderer;
    private readonly DecoderWorker _worker;
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly Channel<Action> _events = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stopMonitor = new();
    private readonly Task _eventLoop;
    private readonly Task _monitor;

    private volatile AudioEngineState _state = AudioEngineState.Closed;
    private volatile Loaded? _loaded;
    private long _generation;
    private long _startFrame;
    private bool _deviceRunning;
    private volatile bool _deviceLost;
    private WorkerFailure? _workerFailure;
    private Exception? _reportedRenderFailure;
    private volatile bool _disposed;

    internal AudioEngine(
        IAudioOutputBackend output,
        string? deviceId,
        IAudioDecoderBackend? decoder,
        AudioFormat format,
        int ringFrames,
        int prefillFrames,
        int periodFrames)
    {
        _format = format;
        _output = output;
        _pipeline = new AudioPipeline(format, periodFrames);
        _safety = new OutputSafetyStage(format);

        _ring = new PcmRingBuffer(format.Channels, ringFrames);
        _renderer = new AudioRenderer(_ring,_pipeline, _safety, format, periodFrames, prefillFrames);

        try
        {
            _device = output.Open(deviceId, format, periodFrames, _renderer);
        }
        catch
        {
            _pipeline.Dispose();
            throw;
        }

        try
        {
            _worker = new DecoderWorker(_ring,_renderer, format, decoder, (generation, exception) =>
                Volatile.Write(ref _workerFailure, new WorkerFailure(generation, exception)));
        }
        catch
        {
            _device.Dispose();
            _pipeline.Dispose();
            throw;
        }

        _device.Notified += OnDeviceNotified;
        _eventLoop = Task.Run(RunEventsAsync);
        _monitor = Task.Run(MonitorAsync);
    }

    public event EventHandler<AudioStateChangedEventArgs>? StateChanged;

    /// <summary>The source played to its end; raised just before the state becomes <see cref="AudioEngineState.Ended"/>.</summary>
    public event EventHandler? Ended;

    /// <summary>
    /// The source or the output failed (the state becomes <see cref="AudioEngineState.Faulted"/>), or something went
    /// wrong that did not stop playback. A processor, callback or tap that throws is reported here once, with what it
    /// threw: the same instance as its registration's <see cref="IAudioRegistration.Failure"/>.
    /// </summary>
    public event EventHandler<AudioErrorEventArgs>? Error;

    public AudioEngineState State => _state;

    /// <summary>What every source is converted to and every processor sees. Fixed for the engine's life.</summary>
    public AudioFormat Format => _format;

    /// <summary>The DSP chain. Usable from the first moment, whatever is open.</summary>
    public IAudioPipeline Pipeline => _pipeline;

    /// <summary>Linear volume, 1 is unchanged and above 1 boosts (the limiter catches peaks). Changes ramp over 5 ms.</summary>
    public float Volume
    {
        get => _safety.Volume;
        set => _safety.Volume = value;
    }

    /// <summary>The open source as its decoder described it, or null when nothing is open.</summary>
    public AudioSourceInfo? SourceInfo => _loaded?.Info;

    public bool CanSeek => _loaded?.CanSeek ?? false;

    /// <summary>The source's length, or null when nothing is open or the length is not known.</summary>
    public TimeSpan? Duration => _loaded?.Length is { } length ? ToTime(length) : null;

    /// <summary>
    /// Where in the source the listener is, as an estimate: the position of the audio entering the pipeline, less what
    /// the safety stage and the device still hold. Never behind where the last seek or open began; the source's length
    /// once ended; zero with nothing open.
    /// </summary>
    public TimeSpan Position
    {
        get
        {
            var loaded = _loaded;
            if (loaded is null)
                return TimeSpan.Zero;

            var start = Volatile.Read(ref _startFrame);
            var (generation, rendered) = _renderer.Position;
            if (_state == AudioEngineState.Ended)
                return ToTime(loaded.Length ?? rendered);

            if (_state == AudioEngineState.Stopped || generation != Volatile.Read(ref _generation))
                return ToTime(start);

            return ToTime(Math.Max(start, rendered - _safety.LatencyFrames - _device.LatencyFrames));
        }
    }

    /// <summary>The source frame of the audio most recently handed to the pipeline, ahead of what is heard.</summary>
    public TimeSpan RenderedPosition => ToTime(_renderer.Position.Frame);

    /// <summary>How far the source has been decoded, ahead of what is rendered; zero with nothing open.</summary>
    public TimeSpan DecodedPosition => _loaded is null ? TimeSpan.Zero : ToTime(_worker.DecodedFrame);

    /// <summary>
    /// A snapshot for finding out why playback is not well. Cheap enough to poll; the figures are read one after
    /// another while audio runs, so they need not agree to the frame.
    /// </summary>
    public AudioDiagnostics GetDiagnostics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var output = _device.GetStats();

        // The reader's position first: the writer's only grows, so the difference cannot come out negative.
        var read = _ring.ReadPosition;
        var buffered = _loaded is null ? 0 : Math.Min(_ring.WritePosition - read, _ring.Capacity);

        return new AudioDiagnostics(
            _renderer.UnderrunEvents,
            _renderer.UnderrunFrames,
            output.LateCallbacks,
            output.LongestGap,
            output.LongestCallback,
            output.BufferDuration,
            ToTime(buffered),
            DecodedPosition,
            _pipeline.BypassedCount);
    }

    /// <summary>
    /// Closes whatever is open, then opens <paramref name="source"/> into <see cref="AudioEngineState.Stopped"/> at the
    /// start. If it cannot be opened the engine is left closed and this throws what the decoder threw. The
    /// cancellation token only covers the wait for earlier commands.
    /// </summary>
    public async Task OpenAsync(AudioSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var _ = await EnterAsync(cancellationToken);

        EnsureDeviceRunning();
        var generation = NextGeneration();
        _renderer.Playing = false;
        _loaded = null;
        SetState(AudioEngineState.Closed);
        Volatile.Write(ref _workerFailure, null);

        var opened = await _worker.OpenAsync(generation, source);
        _loaded = new Loaded(opened.Info, opened.Length, opened.CanSeek);
        Volatile.Write(ref _startFrame, 0);
        SetState(AudioEngineState.Stopped);
    }

    /// <summary>Plays from where it is; from the start when it has ended.</summary>
    /// <exception cref="InvalidOperationException">Nothing is open, the engine is faulted, or the source ended and cannot seek back to the start.</exception>
    /// <exception cref="AudioBackendException">The output device could not be started; nothing has changed.</exception>
    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await EnterAsync(cancellationToken);
        RequireOpen();
        if (_state == AudioEngineState.Playing)
            return;

        if (_state == AudioEngineState.Ended)
        {
            if (!_loaded!.CanSeek)
                throw new InvalidOperationException("The source ended and cannot seek back to the start.");

            await SeekCoreAsync(0);
        }

        EnsureDeviceRunning();
        _renderer.Playing = true;
        SetState(AudioEngineState.Playing);
    }

    /// <summary>Fades out and holds the position. Does nothing unless playing.</summary>
    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await EnterAsync(cancellationToken);
        RequireOpen();
        if (_state != AudioEngineState.Playing)
            return;

        _renderer.Playing = false;
        SetState(AudioEngineState.Paused);
    }

    /// <summary>
    /// Stops and rewinds to the start. A source that cannot seek cannot be rewound, so it is closed instead.
    /// </summary>
    /// <exception cref="InvalidOperationException">Nothing is open, or the engine is faulted.</exception>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await EnterAsync(cancellationToken);
        RequireOpen();

        if (!_loaded!.CanSeek)
        {
            await CloseCoreAsync();
            return;
        }

        _renderer.Playing = false;
        if (!(_state == AudioEngineState.Stopped && Volatile.Read(ref _startFrame) == 0))
            await SeekCoreAsync(0);

        SetState(AudioEngineState.Stopped);
    }

    /// <summary>
    /// Moves to <paramref name="position"/> (limited to the length, when known) and carries on in the same state; a
    /// source that had ended becomes <see cref="AudioEngineState.Paused"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Nothing is open, or the engine is faulted.</exception>
    /// <exception cref="NotSupportedException">The source cannot seek.</exception>
    /// <exception cref="AudioBackendException">The output device could not be started; nothing has changed.</exception>
    public async Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, TimeSpan.Zero);
        using var _ = await EnterAsync(cancellationToken);
        RequireOpen();

        var loaded = _loaded!;
        if (!loaded.CanSeek)
            throw new NotSupportedException("The source cannot seek.");

        var frame = (long)Math.Round(position.TotalSeconds * _format.SampleRate);
        if (loaded.Length is { } length)
            frame = Math.Min(frame, length);

        await SeekCoreAsync(frame);
        if (_state == AudioEngineState.Ended)
            SetState(AudioEngineState.Paused);
    }

    /// <summary>Fades out, releases the source and stops the device. Does nothing when already closed.</summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await EnterAsync(cancellationToken);
        if (_state != AudioEngineState.Closed)
            await CloseCoreAsync();
    }

    /// <summary>Closes, stops every thread, and releases the device and the backends given to the builder.</summary>
    public async ValueTask DisposeAsync()
    {
        await _commands.WaitAsync();
        if (_disposed)
        {
            _commands.Release();
            return;
        }

        _disposed = true;
        try
        {
            if (_state != AudioEngineState.Closed)
                await CloseCoreAsync();
        }
        catch (Exception)
        {
            // Going away anyway.
        }
        finally
        {
            _commands.Release();
        }

        await _stopMonitor.CancelAsync();
        await _monitor;

        // The order matters. The device's callback runs the pipeline, so the pipeline (and the processors in it) goes
        // only after the device has returned from disposing: no callback runs then. If it cannot say it has stopped,
        // the processors are left alone. The worker's disposal joins its thread.
        List<Exception>? failures = null;
        var deviceStopped = Release(_device, ref failures);
        Release(_worker, ref failures);
        if (deviceStopped)
            Release(_pipeline, ref failures);

        _device.Notified -= OnDeviceNotified;
        Release(_output, ref failures);

        _events.Writer.Complete();
        await _eventLoop;
        _stopMonitor.Dispose();

        if (failures is not null)
            throw new AggregateException("Disposing the engine failed.", failures);
    }

    private static bool Release(IDisposable disposable, ref List<Exception>? failures)
    {
        try
        {
            disposable.Dispose();
            return true;
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
            return false;
        }
    }

    // Commands, under the semaphore -----------------------------------------------------------------------------

    private async Task<Releaser> EnterAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _commands.WaitAsync(cancellationToken);
        if (_disposed)
        {
            _commands.Release();
            throw new ObjectDisposedException(nameof(AudioEngine));
        }

        return new Releaser(_commands);
    }

    private readonly struct Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }

    private void RequireOpen()
    {
        if (_state is AudioEngineState.Closed)
            throw new InvalidOperationException("Nothing is open.");

        if (_state is AudioEngineState.Faulted)
            throw new InvalidOperationException("The engine is faulted; open a source again or close it.");
    }

    /// <summary>Starts a new generation at <paramref name="frame"/>; the old audio fades out meanwhile. A failure faults the engine.</summary>
    private async Task SeekCoreAsync(long frame)
    {
        EnsureDeviceRunning();
        var generation = NextGeneration();

        try
        {
            await _worker.SeekAsync(generation, frame);
        }
        catch (Exception exception)
        {
            Fault(exception);
            throw;
        }

        Volatile.Write(ref _startFrame, frame);
    }

    private async Task CloseCoreAsync()
    {
        _renderer.Playing = false;

        // Let what is playing fade out before the source goes.
        if (_deviceRunning)
        {
            NextGeneration();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            while (!_renderer.IsSilent && stopwatch.Elapsed < FadeOutWait)
                await Task.Delay(1);
        }

        await _worker.CloseAsync();
        _loaded = null;
        Volatile.Write(ref _startFrame, 0);
        SetState(AudioEngineState.Closed);
        StopDevice();
    }

    private long NextGeneration()
    {
        var generation = Volatile.Read(ref _generation) + 1;
        Volatile.Write(ref _generation, generation);
        _renderer.BeginGeneration(generation);
        return generation;
    }

    private void EnsureDeviceRunning()
    {
        if (_deviceRunning)
            return;

        _device.Start();
        _deviceRunning = true;
    }

    private void StopDevice()
    {
        if (!_deviceRunning)
            return;

        _device.Stop();
        _deviceRunning = false;
    }

    private void Fault(Exception exception)
    {
        _renderer.Playing = false;
        SetState(AudioEngineState.Faulted);
        Enqueue(() => Error?.Invoke(this, new AudioErrorEventArgs(exception)));
    }

    private void SetState(AudioEngineState state)
    {
        var previous = _state;
        if (previous == state)
            return;

        _state = state;
        Enqueue(() => StateChanged?.Invoke(this, new AudioStateChangedEventArgs(previous, state)));
    }

    private TimeSpan ToTime(long frames) => TimeSpan.FromSeconds(frames / (double)_format.SampleRate);

    // Monitor: notices what the audio and decoder threads cannot say for themselves ------------------------------

    private void OnDeviceNotified(object? sender, AudioDeviceNotificationEventArgs e)
    {
        if (e.Kind == AudioDeviceNotification.Lost)
            _deviceLost = true;
    }

    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(MonitorInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopMonitor.Token))
            {
                // A command in progress is looking after things itself; try again next time.
                if (!_commands.Wait(0))
                    continue;

                try
                {
                    Tick();
                }
                catch (Exception exception)
                {
                    Enqueue(() => Error?.Invoke(this, new AudioErrorEventArgs(exception)));
                }
                finally
                {
                    _commands.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Tick()
    {
        if (_disposed)
            return;

        // Nothing is rendering when the device is stopped, so retired processors can go. Not when paused: playback
        // continues where it left off, and they still have to fade out there.
        _pipeline.Collect(quiescent: !_deviceRunning && _state != AudioEngineState.Paused);

        foreach (var thrown in _pipeline.TakeFailures())
            Enqueue(() => Error?.Invoke(this, new AudioErrorEventArgs(thrown)));

        var generation = Volatile.Read(ref _generation);
        var state = _state;

        if (Volatile.Read(ref _workerFailure) is { } failure)
        {
            Volatile.Write(ref _workerFailure, null);
            if (failure.Generation == generation && state is not (AudioEngineState.Closed or AudioEngineState.Faulted))
            {
                Fault(failure.Exception);
                state = AudioEngineState.Faulted;
            }
        }

        if (_deviceLost && state != AudioEngineState.Closed)
        {
            _deviceLost = false;
            Fault(new AudioBackendException("The output device was lost."));
            state = AudioEngineState.Faulted;
        }

        if (_renderer.Failure is { } renderFailure && !ReferenceEquals(renderFailure, _reportedRenderFailure))
        {
            _reportedRenderFailure = renderFailure;
            Enqueue(() => Error?.Invoke(this, new AudioErrorEventArgs(renderFailure)));
        }

        if (state == AudioEngineState.Playing && _renderer.EndedGeneration == generation)
        {
            _renderer.Playing = false;
            Enqueue(() => Ended?.Invoke(this, EventArgs.Empty));
            SetState(AudioEngineState.Ended);
            state = AudioEngineState.Ended;
        }

        // Silent for good, and the renderer has taken up the latest generation, so nothing is left to cut off.
        if (_deviceRunning && state != AudioEngineState.Playing
            && (state == AudioEngineState.Closed || _renderer.Generation == generation) && _renderer.IsSilent)
        {
            StopDevice();
        }
    }

    // Events ---------------------------------------------------------------------------------------------------

    private void Enqueue(Action raise) => _events.Writer.TryWrite(raise);

    private async Task RunEventsAsync()
    {
        await foreach (var raise in _events.Reader.ReadAllAsync())
        {
            try
            {
                raise();
            }
            catch (Exception)
            {
                // A handler's failure is its own.
            }
        }
    }
}
