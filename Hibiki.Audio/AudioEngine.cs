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

public sealed class AudioAdvancedEventArgs(AudioSource source) : EventArgs
{
    /// <summary>
    /// The source now playing: the instance given to <see cref="AudioEngine.SetNextAsync(AudioSource?, CancellationToken)"/>.
    /// </summary>
    public AudioSource Source { get; } = source;
}

public sealed class AudioErrorEventArgs(Exception exception) : EventArgs
{
    public Exception Exception { get; } = exception;
}

/// <summary>
/// Plays one source at a time, and can go on to a next one without a gap: decodes it on a thread of its own into a ring, runs it through the DSP pipeline and a
/// safety stage in the output device's callback. Build one with <see cref="AudioEngineBuilder"/>.
/// </summary>
/// <remarks>
/// Commands run one at a time, in the order they are called, except that
/// <see cref="SetNextAsync(AudioSource?, CancellationToken)"/> lets others run while it opens its source. An invalid command (playing with nothing open, anything
/// but open or close when faulted) throws <see cref="InvalidOperationException"/>; asking for what already is, such as
/// playing while playing, does nothing. Events are raised one after another on a thread of the engine's own, so a
/// handler may call the engine; a handler that throws is ignored. The output device runs only while something is, or
/// is about to be, heard. A device that stops asking for audio is replaced, keeping the state and the position.
/// </remarks>
public sealed class AudioEngine : IAsyncDisposable
{
    private sealed record Loaded(AudioSourceInfo Info, long? Length, bool CanSeek, long Track, AudioSource Source);

    private sealed record WorkerFailure(long Generation, Exception Exception);

    private static readonly TimeSpan MonitorInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan FadeOutWait = TimeSpan.FromMilliseconds(100);

    // A started device calls continuously. One that has not for this many monitor ticks (a second or so) is replaced.
    // Ticks rather than time, so that a suspended process does not count. The wait leaves an audio system that moves
    // the stream by itself, stopping it to do so, to finish.
    private const int SilentTicksBeforeReplacing = 100;
    private const int Replacements = 5; // in a row with no callback, before the engine faults

    private readonly AudioFormat _format;
    private readonly IAudioOutputBackend _output;
    private string? _deviceId; // the chosen device, null for the system default; changed under _deviceGate
    private readonly int _periodFrames;
    private readonly Lock _deviceGate = new(); // for GetDiagnostics and CurrentDevice, which do not take _commands
    private readonly PcmRingBuffer _ring;
    private readonly AudioPipeline _pipeline;
    private readonly OutputSafetyStage _safety;
    private readonly AudioRenderer _renderer;
    private readonly ITimeStretcher? _stretcher;
    private readonly DecoderWorker _worker;
    private readonly IAudioDecoderBackend? _decoderBackend;
    private readonly Dictionary<long, Loaded> _following = []; // given to the worker as next, and not yet reached
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly Channel<Action> _events = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stopMonitor = new();
    private readonly Task _eventLoop;
    private readonly Task _monitor;

    private volatile AudioEngineState _state = AudioEngineState.Closed;
    private volatile Loaded? _loaded;
    private long _generation;
    private long _startFrame;
    private long _tracks; // the last track number given out
    private long _queued; // the track that is to follow, or 0
    private long _nextRequest; // changes when a SetNextAsync still opening is no longer wanted
    private bool _deviceRunning;
    private volatile IAudioOutputDevice? _device; // null after a device could not be replaced
    private AudioOutputStats _replacedStats;
    private long _callbacksSeen;
    private int _silentTicks;
    private int _replacements;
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
        int periodFrames,
        ITimeStretcher? stretcher)
    {
        _stretcher = stretcher;
        _decoderBackend = decoder;
        _format = format;
        _output = output;
        _deviceId = string.IsNullOrEmpty(deviceId) ? null : deviceId;
        _periodFrames = periodFrames;
        _pipeline = new AudioPipeline(format, periodFrames);
        _safety = new OutputSafetyStage(format);

        _ring = new PcmRingBuffer(format.Channels, ringFrames);
        _renderer = new AudioRenderer(_ring,_pipeline, _safety, format, periodFrames, prefillFrames, stretcher);

        try
        {
            _device = output.Open(_deviceId, format, periodFrames, _renderer);
        }
        catch
        {
            _pipeline.Dispose();
            throw;
        }

        try
        {
            _worker = new DecoderWorker(_ring,_renderer, format, decoder, (generation, exception) =>
                Volatile.Write(ref _workerFailure, new WorkerFailure(generation, exception)),
                (_, exception) => Enqueue(() => Error?.Invoke(this, new AudioErrorEventArgs(exception))));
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

    /// <summary>
    /// Playback has gone on from one source to the one given to
    /// <see cref="SetNextAsync(AudioSource?, CancellationToken)"/>: <see cref="SourceInfo"/>, <see cref="Duration"/> and
    /// <see cref="Position"/> are now that one's. There is no <see cref="Ended"/> in between.
    /// </summary>
    public event EventHandler<AudioAdvancedEventArgs>? Advanced;

    /// <summary>
    /// The source played to its end, with nothing to follow it. Comes before the <see cref="StateChanged"/> that says so; like every event it is
    /// delivered on a thread of the engine's own, so <see cref="State"/> may already read otherwise by then.
    /// </summary>
    public event EventHandler? Ended;

    /// <summary>
    /// The source or the output failed (the state becomes <see cref="AudioEngineState.Faulted"/>), or something went
    /// wrong that did not stop playback. A processor, callback or tap that throws is reported here once, with what it
    /// threw: the same instance as its registration's <see cref="IAudioRegistration.Failure"/>.
    /// </summary>
    public event EventHandler<AudioErrorEventArgs>? Error;

    /// <summary>
    /// Audio now goes to another device, or to the same one opened again: the audio system moved the stream, or the
    /// engine replaced a device that stopped, or <see cref="SetDeviceAsync"/> chose another. Playback carries on. One
    /// change may raise this more than once.
    /// </summary>
    public event EventHandler? DeviceChanged;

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

    /// <summary>
    /// How fast the source plays, from 0.5 to 2, 1 being as recorded; the pitch moves with it unless
    /// <see cref="KeepPitch"/> is on. Stays until changed, also
    /// across sources. <see cref="Position"/> and <see cref="Duration"/> remain in the source's own time. May be set
    /// from any thread.
    /// </summary>
    public double Speed
    {
        get => _renderer.Speed;
        set
        {
            if (!(value >= SpeedStage.MinimumSpeed && value <= SpeedStage.MaximumSpeed))
                throw new ArgumentOutOfRangeException(nameof(value), value, "The speed must be between 0.5 and 2.");

            _renderer.Speed = value;
        }
    }

    /// <summary>
    /// Whether <see cref="KeepPitch"/> and <see cref="PitchShift"/> can be used: the engine was built with a time
    /// stretcher.
    /// </summary>
    public bool SupportsPitch => _stretcher is not null;

    /// <summary>A change of <see cref="Speed"/> leaves the pitch alone. Off by default. May be set from any thread.</summary>
    /// <exception cref="NotSupportedException">Turned on while <see cref="SupportsPitch"/> is false.</exception>
    public bool KeepPitch
    {
        get => _renderer.KeepPitch;
        set
        {
            if (value)
                RequireStretcher();

            _renderer.KeepPitch = value;
        }
    }

    /// <summary>
    /// Raises or lowers the pitch without changing the speed, in semitones from -12 to 12. With <see cref="KeepPitch"/>
    /// off it comes on top of what the speed does to the pitch. May be set from any thread.
    /// </summary>
    /// <exception cref="NotSupportedException">Set to other than 0 while <see cref="SupportsPitch"/> is false.</exception>
    public double PitchShift
    {
        get => _renderer.PitchShift;
        set
        {
            if (!(value >= -12 && value <= 12))
                throw new ArgumentOutOfRangeException(nameof(value), value, "The shift must be between -12 and 12 semitones.");

            if (value != 0)
                RequireStretcher();

            _renderer.PitchShift = value;
        }
    }

    private void RequireStretcher()
    {
        if (_stretcher is null)
            throw new NotSupportedException("The engine was built without a time stretcher.");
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
            var (generation, rendered, track) = _renderer.TrackPosition;
            if (_state == AudioEngineState.Ended)
                return ToTime(loaded.Length ?? rendered);

            if (_state == AudioEngineState.Stopped || generation != Volatile.Read(ref _generation))
                return ToTime(start);

            // Already in the next one, which the monitor has yet to take up.
            if (track != loaded.Track)
                return ToTime(loaded.Length ?? start);

            // What is still on its way out is counted in output frames, each worth Speed frames of the source.
            var held = (long)((_pipeline.LatencyFrames + _safety.LatencyFrames + (_device?.LatencyFrames ?? 0)) * Speed);
            return ToTime(Math.Max(start, rendered - held));
        }
    }

    /// <summary>The source frame of the audio most recently handed to the pipeline, ahead of what is heard.</summary>
    public TimeSpan RenderedPosition => ToTime(_renderer.Position.Frame);

    /// <summary>How far the source has been decoded, ahead of what is rendered; zero with nothing open.</summary>
    public TimeSpan DecodedPosition
    {
        get
        {
            var loaded = _loaded;
            if (loaded is null)
                return TimeSpan.Zero;

            // Once decoding has run on into the next one, this one is all decoded.
            return ToTime(_worker.DecodedTrack == loaded.Track ? _worker.DecodedFrame : loaded.Length ?? _worker.DecodedFrame);
        }
    }

    /// <summary>
    /// A snapshot for finding out why playback is not well. Cheap enough to poll; the figures are read one after
    /// another while audio runs, so they need not agree to the frame.
    /// </summary>
    public AudioDiagnostics GetDiagnostics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AudioOutputStats output;
        lock (_deviceGate)
            output = _device is { } device ? Combine(_replacedStats, device.GetStats()) : _replacedStats;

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
    /// Where the audio goes: the name of the device now in use, with the id that was chosen, or an empty id (and
    /// <see cref="AudioDeviceInfo.IsDefault"/>) when following the system default. Null when no device could be opened.
    /// Asks the audio system for the name, so read it on <see cref="DeviceChanged"/> rather than continually.
    /// </summary>
    public AudioDeviceInfo? CurrentDevice
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_deviceGate)
                return _device is { } device ? new AudioDeviceInfo(_deviceId ?? "", device.Name, _deviceId is null) : null;
        }
    }

    /// <summary>
    /// What the output device itself runs at, which the audio system converts <see cref="Format"/> to. Null when no
    /// device could be opened. Like <see cref="CurrentDevice"/>, read it on <see cref="DeviceChanged"/>.
    /// </summary>
    public AudioFormat? DeviceFormat
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_deviceGate)
                return _device?.DeviceFormat;
        }
    }

    /// <summary>The output devices connected now.</summary>
    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _output.GetDevices();
    }

    /// <summary>
    /// Moves the output to the device with this id, from <see cref="GetDevices"/>, or with null or "" to the system
    /// default. State and position are kept; what is playing fades out on the old device and in on the new one.
    /// </summary>
    /// <remarks>
    /// Asking for the choice already in use does nothing. Should the chosen device be lost later, the engine moves to the
    /// system default and stays with it, even if the device comes back.
    /// </remarks>
    /// <exception cref="AudioBackendException">The device cannot be opened or started; nothing has changed.</exception>
    public async Task SetDeviceAsync(string? deviceId, CancellationToken cancellationToken = default)
    {
        var chosen = string.IsNullOrEmpty(deviceId) ? null : deviceId;
        using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);
        var old = _device;
        if (old is not null && chosen == _deviceId)
            return;

        // Opened stopped, beside the old one: if it cannot be, nothing has happened yet.
        var next = _output.Open(chosen, _format, _periodFrames, _renderer);
        var playing = _renderer.Playing;
        try
        {
            if (_deviceRunning)
            {
                // Let the sound die away: the ramp, then what the device still holds.
                _renderer.Playing = false;
                await WaitForSilenceAsync().ConfigureAwait(false);
                await Task.Delay(ToTime(old?.LatencyFrames ?? 0), CancellationToken.None).ConfigureAwait(false);

                // Stopped first: two devices must never render at once.
                TryTo(old, device => device.Stop());
                next.Start();
            }
        }
        catch
        {
            next.Dispose();
            if (_deviceRunning)
                TryTo(old, device => device.Start()); // if it will not, CheckDevice sees no calls and replaces it

            _renderer.Playing = playing;
            throw;
        }

        CloseDevice();
        Adopt(next, chosen);
        _silentTicks = 0;
        _replacements = 0;
        _renderer.Playing = playing;
    }

    /// <summary>
    /// Closes whatever is open, then opens <paramref name="source"/> into <see cref="AudioEngineState.Stopped"/> at the
    /// start. If it cannot be opened the engine is left closed and this throws what the decoder threw. When this fails,
    /// a stream source's stream is disposed unless it was made with leaveOpen.
    /// </summary>
    /// <remarks>
    /// Cancelling while this waits for earlier commands changes nothing. Cancelling while the source is being opened
    /// leaves the engine closed, what was open before included; it takes effect once a read in progress returns.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task OpenAsync(AudioSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            await OpenCoreAsync(source, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                source.Discard();
            }
            catch (Exception)
            {
                // Why it did not open matters more.
            }

            throw;
        }
    }

    private async Task OpenCoreAsync(AudioSource source, CancellationToken cancellationToken)
    {
        using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);

        EnsureDeviceRunning();
        var generation = NextGeneration();
        _renderer.Playing = false;
        _loaded = null;
        ForgetNext();
        SetState(AudioEngineState.Closed);
        Volatile.Write(ref _workerFailure, null);

        var track = ++_tracks;
        var opened = await _worker.OpenAsync(generation, source, cancellationToken: cancellationToken, track: track).ConfigureAwait(false);
        _loaded = new Loaded(opened.Info, opened.Length, opened.CanSeek, track, source);
        Volatile.Write(ref _startFrame, 0);
        SetState(AudioEngineState.Stopped);
    }

    /// <summary>
    /// Sets what plays when the current source ends, without a gap, in place of what was set before; null for nothing.
    /// The source is opened here and now, while playback and other commands carry on. When playback reaches it,
    /// <see cref="Advanced"/> is raised. <see cref="SeekAsync"/> and <see cref="StopAsync"/> keep it;
    /// <see cref="OpenAsync"/> and <see cref="CloseAsync"/> drop it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// If the current source has already ended, the new one starts playing at once. The engine reads a little ahead of
    /// what is heard, so in the last fraction of a second a source set before can no longer be taken back: it plays,
    /// <see cref="Advanced"/> says which it is, and this one follows it.
    /// </para>
    /// <para>
    /// A call still opening is cancelled by a later one, and by an open or close. If the source cannot be opened this
    /// throws and what was set before stays. As with <see cref="OpenAsync"/>, a stream that does not get used is
    /// disposed unless it was made with leaveOpen.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Nothing is open, or the engine is faulted.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled, or the call was overtaken.</exception>
    public Task SetNextAsync(AudioSource? source, CancellationToken cancellationToken = default) =>
        SetNextAsync(source, TimeSpan.Zero, cancellationToken);

    /// <summary>
    /// As <see cref="SetNextAsync(AudioSource?, CancellationToken)"/>, with the next source fading in over the end of
    /// the current one for <paramref name="crossfade"/>, at equal power. <see cref="Advanced"/> is raised, and
    /// <see cref="Position"/> and <see cref="Duration"/> turn to the next source, as the fade begins.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fade is never longer than half of either source. It needs the current source to say its length and to be
    /// seekable; otherwise the next one follows without a gap, as it does with zero. The engine decodes ahead by the
    /// ring (<see cref="AudioEngineBuilder.WithRing"/>), so call this earlier than that before the fade is due: later
    /// the fade is shorter, or there is none.
    /// </para>
    /// <para>
    /// The fade is counted in source time, so it passes faster at a higher <see cref="Speed"/>. A seek once the next
    /// source has been taken up goes to that one and drops the rest of the old.
    /// </para>
    /// </remarks>
    /// <param name="crossfade">From zero up to 30 seconds.</param>
    public async Task SetNextAsync(AudioSource? source, TimeSpan crossfade, CancellationToken cancellationToken = default)
    {
        IAudioDecoder? decoder = null;
        var handedOver = false;
        try
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(crossfade, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(crossfade, TimeSpan.FromSeconds(30));

            long request;
            using (await EnterAsync(cancellationToken).ConfigureAwait(false))
            {
                RequireOpen();
                request = ++_nextRequest;
                if (source is null)
                {
                    if (_queued != 0)
                        await _worker.SetNextAsync(null).ConfigureAwait(false);

                    _queued = 0;
                    return;
                }
            }

            // Not on the decoder thread, which has the current source to keep up with.
            decoder = await Task.Run(() => source.Open(_decoderBackend, _format, cancellationToken), CancellationToken.None).ConfigureAwait(false);

            using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);
            if (request != _nextRequest || _state is AudioEngineState.Closed or AudioEngineState.Faulted)
                throw new OperationCanceledException("Another command overtook this one.");

            cancellationToken.ThrowIfCancellationRequested();
            var next = DecoderTrack.Create(++_tracks, decoder, source, (long)Math.Round(crossfade.TotalSeconds * _format.SampleRate));
            _following[next.Id] = new Loaded(next.Opened.Info, next.Opened.Length, next.Opened.CanSeek, next.Id, source);
            await _worker.SetNextAsync(next).ConfigureAwait(false);
            handedOver = true; // the worker's now, stream and all
            _queued = next.Id;

            if (_state == AudioEngineState.Ended)
                await StartNextAsync().ConfigureAwait(false);
        }
        catch when (!handedOver)
        {
            try
            {
                if (decoder is not null)
                    decoder.Dispose();
                else
                    source?.Discard();
            }
            catch (Exception)
            {
                // Why it did not work matters more.
            }

            throw;
        }
    }

    /// <summary>Plays from where it is; from the start when it has ended.</summary>
    /// <exception cref="InvalidOperationException">Nothing is open, the engine is faulted, or the source ended and cannot seek back to the start.</exception>
    /// <exception cref="AudioBackendException">The output device could not be started; nothing has changed.</exception>
    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);
        RequireOpen();
        if (_state == AudioEngineState.Playing)
            return;

        if (_state == AudioEngineState.Ended)
        {
            if (!_loaded!.CanSeek)
                throw new InvalidOperationException("The source ended and cannot seek back to the start.");

            await SeekCoreAsync(0).ConfigureAwait(false);
        }

        EnsureDeviceRunning();
        _renderer.Playing = true;
        SetState(AudioEngineState.Playing);
    }

    /// <summary>Fades out and holds the position. Does nothing unless playing.</summary>
    public async Task PauseAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);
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
        using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);
        RequireOpen();

        if (!_loaded!.CanSeek)
        {
            await CloseCoreAsync().ConfigureAwait(false);
            return;
        }

        _renderer.Playing = false;
        if (!(_state == AudioEngineState.Stopped && Volatile.Read(ref _startFrame) == 0))
            await SeekCoreAsync(0).ConfigureAwait(false);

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
        using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);
        RequireOpen();

        var loaded = _loaded!;
        if (!loaded.CanSeek)
            throw new NotSupportedException("The source cannot seek.");

        var frame = (long)Math.Round(position.TotalSeconds * _format.SampleRate);
        if (loaded.Length is { } length)
            frame = Math.Min(frame, length);

        await SeekCoreAsync(frame).ConfigureAwait(false);
        if (_state == AudioEngineState.Ended)
            SetState(AudioEngineState.Paused);
    }

    /// <summary>Fades out, releases the source and stops the device. Does nothing when already closed.</summary>
    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        using var _ = await EnterAsync(cancellationToken).ConfigureAwait(false);
        if (_state != AudioEngineState.Closed)
            await CloseCoreAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Closes, stops every thread, and releases the device and the backends given to the builder. Once this has begun no
    /// further event is raised; a handler already running is waited for only until it returns or first awaits.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _commands.WaitAsync().ConfigureAwait(false);
        if (_disposed)
        {
            _commands.Release();
            return;
        }

        _disposed = true;
        try
        {
            if (_state != AudioEngineState.Closed)
                await CloseCoreAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Going away anyway.
        }
        finally
        {
            _commands.Release();
        }

        await _stopMonitor.CancelAsync().ConfigureAwait(false);
        await _monitor.ConfigureAwait(false);

        // The order matters. The device's callback runs the pipeline, so the pipeline (and the processors in it) goes
        // only after the device has returned from disposing: no callback runs then. If it cannot say it has stopped,
        // the processors are left alone. The worker's disposal joins its thread.
        List<Exception>? failures = null;
        var device = _device;
        var deviceStopped = device is null || Release(device, ref failures);
        Release(_worker, ref failures);
        if (deviceStopped)
        {
            Release(_pipeline, ref failures);
            if (_stretcher is not null)
                Release(_stretcher, ref failures);
        }

        if (device is not null)
            device.Notified -= OnDeviceNotified;

        Release(_output, ref failures);

        _events.Writer.Complete();
        await _eventLoop.ConfigureAwait(false);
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
        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            _commands.Release();
            throw new ObjectDisposedException(nameof(AudioEngine));
        }

        // A command acts on the source playback has got to, whether or not the monitor has seen it.
        TakeUpNext();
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
            await _worker.SeekAsync(generation, frame, _loaded!.Track).ConfigureAwait(false);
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
            await WaitForSilenceAsync().ConfigureAwait(false);
        }

        await _worker.CloseAsync().ConfigureAwait(false);
        _loaded = null;
        ForgetNext();
        Volatile.Write(ref _startFrame, 0);
        SetState(AudioEngineState.Closed);
        StopDevice();
    }

    private void ForgetNext()
    {
        _nextRequest++;
        _queued = 0;
        _following.Clear();
    }

    /// <summary>Makes the next source the current one, if the renderer has got to it.</summary>
    private void TakeUpNext()
    {
        var (generation, _, track) = _renderer.TrackPosition;
        if (_loaded is not { } loaded || generation != _generation || track == loaded.Track)
            return;

        if (_following.Remove(track, out var next))
            Advance(next);
    }

    private void Advance(Loaded next)
    {
        _loaded = next;
        Volatile.Write(ref _startFrame, 0);
        _following.Remove(next.Track);
        if (_queued == next.Track)
            _queued = 0;

        Enqueue(() => Advanced?.Invoke(this, new AudioAdvancedEventArgs(next.Source)));
    }

    /// <summary>
    /// Plays the next source after the audio has ended: it came too late to follow on, or could not.
    /// </summary>
    private async Task StartNextAsync()
    {
        var next = _following[_queued];
        EnsureDeviceRunning();
        var generation = NextGeneration();
        try
        {
            await _worker.StartNextAsync(generation).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Fault(exception);
            throw;
        }

        Advance(next);
        _renderer.Playing = true;
        SetState(AudioEngineState.Playing);
    }

    private async Task WaitForSilenceAsync()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!_renderer.IsSilent && stopwatch.Elapsed < FadeOutWait)
            await Task.Delay(1).ConfigureAwait(false);
    }

    // For a device that may be on its way out: failing to stop or start it is not news.
    private static void TryTo(IAudioOutputDevice? device, Action<IAudioOutputDevice> action)
    {
        try
        {
            if (device is not null)
                action(device);
        }
        catch (AudioBackendException)
        {
        }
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

        try
        {
            (_device ?? throw new AudioBackendException("No output device is open.")).Start();
        }
        catch (AudioBackendException)
        {
            // It may have gone while it was stopped. If a new one will not do either, this throws.
            ReplaceDevice().Start();
        }

        _deviceRunning = true;
        _silentTicks = 0;
    }

    private void StopDevice()
    {
        if (!_deviceRunning)
            return;

        _device?.Stop();
        _deviceRunning = false;
    }

    /// <summary>Closes the device and opens the chosen one again, or, giving up that choice, the default.</summary>
    private IAudioOutputDevice ReplaceDevice()
    {
        // Closed first: two devices must never render at once.
        CloseDevice();

        var chosen = _deviceId;
        IAudioOutputDevice device;
        try
        {
            device = _output.Open(chosen, _format, _periodFrames, _renderer);
        }
        catch (AudioBackendException) when (chosen is not null)
        {
            device = _output.Open(null, _format, _periodFrames, _renderer);
            chosen = null; // the choice is dropped: the audio does not jump back when the device does
        }

        Adopt(device, chosen);
        return device;
    }

    private void Adopt(IAudioOutputDevice device, string? deviceId)
    {
        device.Notified += OnDeviceNotified;
        lock (_deviceGate)
        {
            _device = device;
            _deviceId = deviceId;
        }

        Enqueue(() => DeviceChanged?.Invoke(this, EventArgs.Empty));
    }

    private void CloseDevice()
    {
        IAudioOutputDevice? old;
        lock (_deviceGate)
        {
            old = _device;
            if (old is null)
                return;

            _replacedStats = Combine(_replacedStats, old.GetStats());
            _device = null;
        }

        old.Notified -= OnDeviceNotified;
        old.Dispose();
    }

    private static AudioOutputStats Combine(AudioOutputStats before, AudioOutputStats now) => new(
        before.Callbacks + now.Callbacks,
        before.Frames + now.Frames,
        before.LateCallbacks + now.LateCallbacks,
        before.LongestGap > now.LongestGap ? before.LongestGap : now.LongestGap,
        before.LongestCallback > now.LongestCallback ? before.LongestCallback : now.LongestCallback,
        now.BufferDuration);

    /// <summary>Replaces a started device that has stopped calling; faults when that does not help.</summary>
    private void CheckDevice()
    {
        var callbacks = _renderer.Callbacks;
        if (callbacks != _callbacksSeen)
        {
            _callbacksSeen = callbacks;
            _silentTicks = 0;
            _replacements = 0;
            return;
        }

        if (++_silentTicks < SilentTicksBeforeReplacing)
            return;

        _silentTicks = 0;
        Exception failure = new AudioBackendException("The output device stopped, and opening it again did not help.");
        if (++_replacements <= Replacements)
        {
            try
            {
                ReplaceDevice().Start();
                return;
            }
            catch (AudioBackendException exception)
            {
                if (_replacements < Replacements)
                    return; // there may be a device by the next time

                failure = exception;
            }
        }

        _replacements = 0;
        _deviceRunning = false;
        CloseDevice();
        if (_state is not (AudioEngineState.Closed or AudioEngineState.Faulted))
            Fault(failure);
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

    // "Lost" is not acted on: an audio system that moves a stream stops it first and says the same. CheckDevice sees
    // whether it came back.
    private void OnDeviceNotified(object? sender, AudioDeviceNotificationEventArgs e)
    {
        if (e.Kind == AudioDeviceNotification.Rerouted)
            Enqueue(() => DeviceChanged?.Invoke(this, EventArgs.Empty));
    }

    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(MonitorInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopMonitor.Token).ConfigureAwait(false))
            {
                // A command in progress is looking after things itself; try again next time.
                if (!_commands.Wait(0))
                    continue;

                try
                {
                    await TickAsync().ConfigureAwait(false);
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

    private async Task TickAsync()
    {
        if (_disposed)
            return;

        if (_deviceRunning)
            CheckDevice();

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

        if (_renderer.Failure is { } renderFailure && !ReferenceEquals(renderFailure, _reportedRenderFailure))
        {
            _reportedRenderFailure = renderFailure;
            Enqueue(() => Error?.Invoke(this, new AudioErrorEventArgs(renderFailure)));
        }

        TakeUpNext();

        if (state == AudioEngineState.Playing && _renderer.EndedGeneration == generation)
        {
            if (_queued != 0 && _worker.HasNext)
            {
                await StartNextAsync().ConfigureAwait(false);
                return;
            }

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
        await foreach (var raise in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // Dropped once disposal has begun: a handler that then called the engine would only be thrown at.
            if (_disposed)
                continue;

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
