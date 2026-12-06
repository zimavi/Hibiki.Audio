using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Rendering;

/// <summary>
/// Fills the device's buffers: takes frames from the ring, runs the pipeline over them in blocks, then the output
/// safety stage over everything, silence included. <see cref="Render"/> belongs to the device's thread and takes no
/// lock and allocates nothing; the other methods are for the thread named on each.
/// </summary>
/// <remarks>
/// A stream generation is one run of audio: an open or a seek starts a new one. The control side calls
/// <see cref="BeginGeneration"/>, the decoder thread then seeks, publishes where the new audio begins in the ring
/// with <see cref="PublishStart"/> and writes it. Until the renderer has found that start it plays silence, so nothing
/// of the old generation is heard after it noticed the change, and on finding it discards what is in the ring before
/// it. Generation 0 is "nothing loaded".
/// </remarks>
internal sealed class AudioRenderer
{
    private readonly PcmRingBuffer _ring;
    private readonly AudioPipeline _pipeline;
    private readonly OutputSafetyStage _safety;
    private readonly AudioFormat _format;
    private readonly int _maximumBlockSize;
    private readonly int _prefillFrames;

    private long _targetGeneration;
    private GenerationStart? _start;
    private StreamEnd? _end;
    private volatile bool _playing;

    // Rendering thread only.
    private long _generation;
    private long _sourceFrame;
    private bool _buffering;
    private bool _bufferingIsUnderrun;
    private bool _discontinuity;
    private bool _draining;
    private int _drainLeft;
    private bool _ended;

    private int _positionVersion;
    private long _positionGeneration;
    private long _positionFrame;
    private long _endedGeneration;
    private long _callbacks;
    private long _underrunEvents;
    private long _underrunFrames;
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
        int prefillFrames)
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
        Volatile.Write(ref _endedGeneration, -1);
    }

    /// <summary>Whether audio is being played. Paused or not, a new generation is still picked up.</summary>
    public bool Playing
    {
        get => _playing;
        set => _playing = value;
    }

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
            while (true)
            {
                var version = Volatile.Read(ref _positionVersion);
                var generation = Volatile.Read(ref _positionGeneration);
                var frame = Volatile.Read(ref _positionFrame);
                Thread.MemoryBarrier();
                if ((version & 1) == 0 && version == Volatile.Read(ref _positionVersion))
                    return (generation, frame);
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

    /// <summary>Control side. Silences the old generation as soon as the renderer sees it.</summary>
    public void BeginGeneration(long generation) => Volatile.Write(ref _targetGeneration, generation);

    /// <summary>Decoder thread. After seeking, before writing the first frame of the generation.</summary>
    /// <param name="ringPosition">The ring's <see cref="PcmRingBuffer.WritePosition"/>: everything before is old.</param>
    /// <param name="sourceFrame">Where in the source, in engine-rate frames, that first frame is.</param>
    public void PublishStart(long generation, long ringPosition, long sourceFrame) =>
        Volatile.Write(ref _start, new GenerationStart(generation, ringPosition, sourceFrame));

    /// <summary>Decoder thread. After the last frame of the generation has been written.</summary>
    public void PublishEnd(long generation, long ringPosition) =>
        Volatile.Write(ref _end, new StreamEnd(generation, ringPosition));

    /// <summary>Rendering thread. Fills <paramref name="output"/> completely; a part of a frame is left silent.</summary>
    public void Render(Span<float> output)
    {
        try
        {
            RenderCore(output);
        }
        catch (Exception exception)
        {
            output.Clear();
            Volatile.Write(ref _failure, exception);
        }
    }

    private void RenderCore(Span<float> output)
    {
        Volatile.Write(ref _callbacks, _callbacks + 1);

        var channels = _format.Channels;
        var whole = output.Length / channels * channels;
        output[whole..].Clear();
        output = output[..whole];

        var waitingForStart = !Follow();

        if (_generation == 0 || waitingForStart || !_playing || _ended)
        {
            output.Clear();
        }
        else
        {
            for (var offset = 0; offset < output.Length; offset += _maximumBlockSize * channels)
                RenderBlock(output.Slice(offset, Math.Min(_maximumBlockSize * channels, output.Length - offset)));
        }

        PublishPosition();
    }

    /// <summary>Switches to the target generation once the decoder has said where it starts.</summary>
    /// <returns>False while the target generation has not started yet: the current one is over.</returns>
    private bool Follow()
    {
        var target = Volatile.Read(ref _targetGeneration);
        if (target == _generation)
            return true;

        if (Volatile.Read(ref _start) is not { } start || start.Generation != target)
            return false;

        _ring.SkipTo(start.RingPosition);
        _pipeline.Reset();
        _safety.Reset();
        _generation = target;
        _sourceFrame = start.SourceFrame;
        _buffering = true;
        _bufferingIsUnderrun = false;
        _discontinuity = true;
        _draining = false;
        _ended = false;
        return true;
    }

    private void RenderBlock(Span<float> block)
    {
        var channels = _format.Channels;
        var frames = block.Length / channels;
        var end = Volatile.Read(ref _end) is { } e && e.Generation == _generation ? e : null;
        var real = 0;
        var ranDry = false;

        // Whatever is not audio from the ring is silence, but it still goes through the safety stage below, so the
        // limiter's delay moves on and its tail comes out.
        if (_draining)
        {
            _drainLeft -= frames;
        }
        else
        {
            if (_buffering && Ready(end))
                _buffering = false;

            if (!_buffering)
            {
                var limit = end is null ? frames : (int)Math.Clamp(end.RingPosition - _ring.ReadPosition, 0, frames);
                real = _ring.Read(block[..(limit * channels)]);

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
                _format.SampleRate, channels, real, _sourceFrame, _generation, AudioPipelineStage.Input, _discontinuity);
            _pipeline.Process(block[..(real * channels)], in context);
            _sourceFrame += real;
            _discontinuity = false;
        }

        // The block that follows the gap is the one that does not continue this one.
        if (ranDry)
            _discontinuity = true;

        _safety.Process(block);

        if (_draining && _drainLeft <= 0)
        {
            _ended = true;
            Volatile.Write(ref _endedGeneration, _generation);
        }
    }

    private bool Ready(StreamEnd? end)
    {
        var available = _ring.AvailableFrames;
        return available >= _prefillFrames || (end is not null && _ring.ReadPosition + available >= end.RingPosition);
    }

    private void PublishPosition()
    {
        Interlocked.Increment(ref _positionVersion); // odd: being written
        Volatile.Write(ref _positionGeneration, _generation);
        Volatile.Write(ref _positionFrame, _sourceFrame);
        Volatile.Write(ref _positionVersion, _positionVersion + 1);
    }

    private sealed record GenerationStart(long Generation, long RingPosition, long SourceFrame);

    private sealed record StreamEnd(long Generation, long RingPosition);
}
