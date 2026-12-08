using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Rendering;

/// <summary>
/// Fills the device's buffers: takes frames from the ring at the chosen speed, runs the pipeline over them in blocks, then the output
/// safety stage over everything, silence included, and finally a 5 ms fade where playback starts or stops.
/// <see cref="Render"/> belongs to the device's thread and takes no lock and allocates nothing; the other methods are
/// for the thread named on each.
/// </summary>
/// <remarks>
/// A stream generation is one run of audio: an open or a seek starts a new one. The control side calls
/// <see cref="BeginGeneration"/>; the old generation then fades out over what is left of it in the ring. The decoder
/// thread seeks, publishes where the new audio begins in the ring with <see cref="PublishStart"/> and writes it. Once
/// the old generation has faded out and the start is known, the renderer discards what is in the ring before the
/// start and continues from there, fading in. Generation 0 is "nothing loaded".
/// <para>
/// Within a generation one track may follow another with nothing in between. The decoder thread writes the next one
/// straight after the last frame of the first and says where that is with <see cref="PublishBoundary"/>; the audio is
/// simply played on, and once past that frame the position counts in the new track.
/// </para>
/// </remarks>
internal sealed class AudioRenderer : IAudioRenderer
{
    private readonly PcmRingBuffer _ring;
    private readonly AudioPipeline _pipeline;
    private readonly OutputSafetyStage _safety;
    private readonly AudioFormat _format;
    private readonly int _maximumBlockSize;
    private readonly int _prefillFrames;
    private readonly int _fadeFrames;
    private readonly SpeedStage _source;

    private double _speed = 1;
    private double _pitchShift;
    private volatile bool _keepPitch;
    private long _targetGeneration;
    private GenerationStart? _start;
    private StreamEnd? _end;
    private Boundary? _boundary;
    private int _renders; // odd while Render runs
    private volatile bool _playing;

    // Rendering thread only.
    private long _generation;
    private long _track;
    private double _sourcePosition; // of the next frame to enter the pipeline; whole while the speed is 1
    private bool _buffering;
    private bool _bufferingIsUnderrun;
    private bool _discontinuity;
    private bool _draining;
    private int _drainLeft;
    private bool _ended;
    private int _fadePosition; // 0 silent .. _fadeFrames full
    private int _fadeHold; // frames of the safety stage's old content still to leave before a fade-in can start

    private int _positionVersion;
    private long _positionGeneration;
    private long _positionFrame;
    private long _positionTrack;
    private long _endedGeneration;
    private long _callbacks;
    private long _underrunEvents;
    private long _underrunFrames;
    private bool _silent = true;
    private Exception? _failure;

    /// <param name="prefillFrames">
    /// How much must be in the ring before audio starts again after a new generation or an underrun, unless the
    /// stream ends sooner. At most the ring's capacity.
    /// </param>
    public AudioRenderer(
        PcmRingBuffer ring,
        AudioPipeline pipeline,
        OutputSafetyStage safety,
        AudioFormat format,
        int maximumBlockSize,
        int prefillFrames,
        ITimeStretcher? stretcher = null)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(safety);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBlockSize);
        ArgumentOutOfRangeException.ThrowIfNegative(prefillFrames);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefillFrames, ring.Capacity);

        _ring = ring;
        _pipeline = pipeline;
        _safety = safety;
        _format = format;
        _maximumBlockSize = maximumBlockSize;
        _prefillFrames = prefillFrames;
        _fadeFrames = Math.Max(1, format.SampleRate / 200); // 5 ms
        _source = new SpeedStage(ring, format.Channels, maximumBlockSize, stretcher);
        Volatile.Write(ref _endedGeneration, -1);
    }

    /// <summary>
    /// Whether audio is wanted. Setting it to false fades the audio out over 5 ms and then plays silence, leaving the
    /// ring and the position alone; true fades it back in. Paused or not, a new generation is still picked up.
    /// </summary>
    public bool Playing
    {
        get => _playing;
        set => _playing = value;
    }

    /// <summary>Source frames per output frame. Any thread; the renderer glides there over one block.</summary>
    public double Speed
    {
        get => Volatile.Read(ref _speed);
        set => Volatile.Write(ref _speed, value);
    }

    /// <summary>Any thread. Only has an effect with a time stretcher.</summary>
    public bool KeepPitch
    {
        get => _keepPitch;
        set => _keepPitch = value;
    }

    /// <summary>In semitones. Any thread. Only has an effect with a time stretcher.</summary>
    public double PitchShift
    {
        get => Volatile.Read(ref _pitchShift);
        set => Volatile.Write(ref _pitchShift, value);
    }

    /// <summary>
    /// True once the output has gone silent for good until something changes: nothing is loaded, the audio has
    /// ended, or it has faded out after <see cref="Playing"/> was set to false or a new generation was begun. The
    /// device can be stopped then without cutting anything off.
    /// </summary>
    public bool IsSilent => Volatile.Read(ref _silent);

    /// <summary>The generation whose audio is being played, or the last one before the renderer has found a new start.</summary>
    public long Generation => Position.Generation;

    /// <summary>
    /// The generation, and the source frame of the next frame to enter the pipeline. That is ahead of what is
    /// audible by the safety stage's delay and the device's buffering.
    /// </summary>
    public (long Generation, long Frame) Position
    {
        get
        {
            var (generation, frame, _) = TrackPosition;
            return (generation, frame);
        }
    }

    /// <summary><see cref="Position"/>, with the track its frame counts in.</summary>
    public (long Generation, long Frame, long Track) TrackPosition
    {
        get
        {
            while (true)
            {
                var version = Volatile.Read(ref _positionVersion);
                var generation = Volatile.Read(ref _positionGeneration);
                var frame = Volatile.Read(ref _positionFrame);
                var track = Volatile.Read(ref _positionTrack);
                Thread.MemoryBarrier();
                if ((version & 1) == 0 && version == Volatile.Read(ref _positionVersion))
                    return (generation, frame, track);
            }
        }
    }

    /// <summary>The generation that played to its end and out of the safety stage, or -1.</summary>
    public long EndedGeneration => Volatile.Read(ref _endedGeneration);

    public long Callbacks => Volatile.Read(ref _callbacks);

    /// <summary>Times the ring ran dry while playing.</summary>
    public long UnderrunEvents => Volatile.Read(ref _underrunEvents);

    /// <summary>Frames of silence played in place of audio that was missing, the wait to refill included.</summary>
    public long UnderrunFrames => Volatile.Read(ref _underrunFrames);

    /// <summary>What the rendering thread last caught, if anything. Rendering went on with silence.</summary>
    public Exception? Failure => Volatile.Read(ref _failure);

    /// <summary>Control side. The renderer fades the old generation out as soon as it sees this.</summary>
    public void BeginGeneration(long generation) => Volatile.Write(ref _targetGeneration, generation);

    /// <summary>Decoder thread. After seeking, before writing the first frame of the generation.</summary>
    /// <param name="ringPosition">The ring's <see cref="PcmRingBuffer.WritePosition"/>: everything before is old.</param>
    /// <param name="sourceFrame">Where in the source, in engine-rate frames, that first frame is.</param>
    /// <param name="track">Which track that is.</param>
    public void PublishStart(long generation, long ringPosition, long sourceFrame, long track = 0) =>
        Volatile.Write(ref _start, new GenerationStart(generation, ringPosition, sourceFrame, track));

    /// <summary>
    /// Decoder thread. Before writing the first frame of a track that follows on: the current one ends before its
    /// frame <paramref name="frame"/>, and <paramref name="track"/> starts there. One at a time: not again before
    /// <see cref="TrackPosition"/> shows the last one passed.
    /// </summary>
    public void PublishBoundary(long generation, long frame, long track) =>
        Volatile.Write(ref _boundary, new Boundary(generation, frame, track));

    /// <summary>
    /// Decoder thread. Takes back everything from <paramref name="ringPosition"/> on, where a track that followed on
    /// begins, with its boundary and end. Fails, changing nothing, when some of it has been read already.
    /// </summary>
    public bool TryCut(long ringPosition)
    {
        var end = Interlocked.Exchange(ref _end, null);
        _ring.Hold(ringPosition);
        WaitForRender();

        var untouched = _ring.ReadPosition <= ringPosition;
        if (untouched)
        {
            _ring.Rewind(ringPosition);
            Volatile.Write(ref _boundary, null);
        }
        else
        {
            Volatile.Write(ref _end, end);
        }

        _ring.Release();
        return untouched;
    }

    /// <summary>
    /// Decoder thread. Takes back the published end, so that more can follow. Fails when the renderer has already got
    /// there.
    /// </summary>
    public bool TryRetractEnd()
    {
        var end = Interlocked.Exchange(ref _end, null);
        if (end is null)
            return true;

        WaitForRender();
        if (_ring.ReadPosition < end.RingPosition)
            return true;

        Volatile.Write(ref _end, end);
        return false;
    }

    // After a change that a Render begun earlier may not have seen: returns once there is no such Render.
    private void WaitForRender()
    {
        var renders = Volatile.Read(ref _renders);
        if ((renders & 1) == 0)
            return;

        var spin = new SpinWait();
        while (Volatile.Read(ref _renders) == renders)
            spin.SpinOnce();
    }

    /// <summary>Decoder thread. After the last frame of the generation has been written.</summary>
    public void PublishEnd(long generation, long ringPosition) =>
        Volatile.Write(ref _end, new StreamEnd(generation, ringPosition));

    /// <summary>Rendering thread. Fills <paramref name="output"/> completely; a part of a frame is left silent.</summary>
    public void Render(Span<float> output)
    {
        Interlocked.Increment(ref _renders); // a full barrier: what follows sees what was changed before
        try
        {
            RenderCore(output);
        }
        catch (Exception exception)
        {
            output.Clear();
            Volatile.Write(ref _failure, exception);
        }
        finally
        {
            Interlocked.Increment(ref _renders);
        }
    }

    private void RenderCore(Span<float> output)
    {
        Volatile.Write(ref _callbacks, _callbacks + 1);

        var channels = _format.Channels;
        var whole = output.Length / channels * channels;
        output[whole..].Clear();
        output = output[..whole];

        var onTarget = Follow();
        var wanted = onTarget && _playing && _generation != 0 && !_ended;

        if (_generation == 0 || _ended || (!wanted && _fadePosition == 0))
        {
            output.Clear();
        }
        else
        {
            for (var offset = 0; offset < output.Length; offset += _maximumBlockSize * channels)
                RenderBlock(output.Slice(offset, Math.Min(_maximumBlockSize * channels, output.Length - offset)), wanted);
        }

        Volatile.Write(ref _silent, _generation == 0 || _ended || (!wanted && _fadePosition == 0));
        PublishPosition();
    }

    /// <summary>Switches to the target generation once the old one has faded out and the decoder has said where it starts.</summary>
    /// <returns>False while the target generation has not been taken up: the current one is over.</returns>
    private bool Follow()
    {
        var target = Volatile.Read(ref _targetGeneration);
        if (target == _generation)
            return true;

        if (_fadePosition > 0 || Volatile.Read(ref _start) is not { } start || start.Generation != target)
            return false;

        _ring.SkipTo(start.RingPosition);
        _source.Reset();
        _pipeline.Reset();
        _safety.Reset();
        _generation = target;
        _track = start.Track;
        _sourcePosition = start.SourceFrame;
        _buffering = true;
        _bufferingIsUnderrun = false;
        _discontinuity = true;
        _draining = false;
        _ended = false;
        return true;
    }

    private void RenderBlock(Span<float> block, bool wanted)
    {
        var channels = _format.Channels;

        // A fade-out only lasts as long as there is fade left: after that the audio stays in the ring.
        var frames = wanted ? block.Length / channels : Math.Min(block.Length / channels, _fadePosition);
        block[(frames * channels)..].Clear();
        if (frames == 0)
            return;

        block = block[..(frames * channels)];
        var end = Volatile.Read(ref _end) is { } e && e.Generation == _generation ? e : null;
        var real = 0;
        var advanced = 0.0;
        var ranDry = false;

        // The audio does not follow on from what was heard before: a first block, a new generation or an underrun.
        // A resume after a pause does follow on, out of the safety stage's delay.
        var fresh = false;

        // Whatever is not audio from the ring is silence, but it still goes through the safety stage below, so the
        // limiter's delay moves on and its tail comes out.
        if (_draining)
        {
            _drainLeft -= frames;
        }
        else
        {
            if (_buffering && Ready(end))
            {
                _buffering = false;
                fresh = true;

                // The fade-in belongs to the audio, which leaves the safety stage after its delay. Until then the
                // output carries on fading out whatever the delay still holds.
                _fadeHold = _safety.LatencyFrames;
            }

            if (!_buffering)
            {
                // The resampler is enough unless the pitch has to differ from what the speed makes of it.
                var speed = Speed;
                var keepPitch = KeepPitch;
                var shift = PitchShift;
                var stretch = shift != 0 || (keepPitch && speed != 1);
                var pitch = Math.Pow(2, shift / 12) * (keepPitch ? 1 : speed);
                (real, advanced) = _source.Read(block, speed, end?.RingPosition, stretch, pitch);

                if (real < frames && end is not null && _ring.ReadPosition == end.RingPosition)
                {
                    _draining = true;
                    _drainLeft = _safety.LatencyFrames - (frames - real);
                }
                else if (real < frames)
                {
                    _buffering = true;
                    _bufferingIsUnderrun = true;
                    ranDry = true;
                    Volatile.Write(ref _underrunEvents, _underrunEvents + 1);
                }
            }

            if (_bufferingIsUnderrun && real < frames && !_draining)
                Volatile.Write(ref _underrunFrames, _underrunFrames + frames - real);
        }

        block[(real * channels)..].Clear();

        if (real > 0)
        {
            var context = new AudioProcessingContext(
                _format.SampleRate, channels, real, (long)_sourcePosition, _generation, AudioPipelineStage.Input, _discontinuity);
            _pipeline.Process(block[..(real * channels)], in context, atOnce: fresh);
            _sourcePosition += advanced;
            _discontinuity = false;
            Cross();
        }

        // The block that follows the gap is the one that does not continue this one.
        if (ranDry)
            _discontinuity = true;

        // The silence that follows audio is where it fades out: the delay still holds its last 5 ms, which leave over
        // the next 5 ms. A stream's own end is not faded.
        var fadeOutFrom = ranDry ? real : _buffering ? 0 : frames;

        _safety.Process(block);
        Fade(block, wanted, fadeOutFrom);

        if (_draining && _drainLeft <= 0)
        {
            _ended = true;
            _fadePosition = 0; // nothing is left to fade, and a later generation must not wait for it
            Volatile.Write(ref _endedGeneration, _generation);
        }
    }

    /// <summary>Counts the position in the next track once audio from it has been taken.</summary>
    private void Cross()
    {
        // Strictly past: with nothing of the next track taken, it can still be cut off.
        if (Volatile.Read(ref _boundary) is { } boundary && boundary.Generation == _generation
            && boundary.Track != _track && _sourcePosition > boundary.Frame)
        {
            _sourcePosition -= boundary.Frame;
            _track = boundary.Track;
        }
    }

    /// <summary>Moves the fade one step per frame towards what is wanted and applies it.</summary>
    /// <param name="fadeOutFrom">The frame (not sample) from which the fade goes down whatever <paramref name="wanted"/> says.</param>
    private void Fade(Span<float> block, bool wanted, int fadeOutFrom)
    {
        var channels = _format.Channels;
        var frames = block.Length / channels;
        if (wanted && fadeOutFrom >= frames && _fadePosition == _fadeFrames && _fadeHold == 0)
            return;

        for (var frame = 0; frame < frames; frame++)
        {
            // While the hold lasts the delay's old content leaves, so the fade can only go down.
            var up = wanted && frame < fadeOutFrom && _fadeHold == 0;
            if (_fadeHold > 0)
                _fadeHold--;

            _fadePosition = up ? Math.Min(_fadeFrames, _fadePosition + 1) : Math.Max(0, _fadePosition - 1);
            var gain = (float)_fadePosition / _fadeFrames;

            foreach (ref var sample in block.Slice(frame * channels, channels))
                sample *= gain;
        }
    }

    private bool Ready(StreamEnd? end)
    {
        var available = _ring.AvailableFrames;
        var speed = Speed;
        var needed = PitchShift != 0 || (KeepPitch && speed != 1)
            ? Math.Min(_ring.Capacity, Math.Max(_prefillFrames, _source.GetStartFrames(speed) + _maximumBlockSize * 2))
            : _prefillFrames;
        return available >= needed || (end is not null && _ring.ReadPosition + available >= end.RingPosition);
    }

    private void PublishPosition()
    {
        Interlocked.Increment(ref _positionVersion); // odd: being written
        Volatile.Write(ref _positionGeneration, _generation);
        Volatile.Write(ref _positionFrame, (long)_sourcePosition);
        Volatile.Write(ref _positionTrack, _track);
        Volatile.Write(ref _positionVersion, _positionVersion + 1);
    }

    private sealed record GenerationStart(long Generation, long RingPosition, long SourceFrame, long Track);

    private sealed record Boundary(long Generation, long Frame, long Track);

    private sealed record StreamEnd(long Generation, long RingPosition);
}
