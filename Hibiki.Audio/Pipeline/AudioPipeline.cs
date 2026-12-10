namespace Hibiki.Audio.Pipeline;

/// <summary>
/// <see cref="Process"/> and <see cref="Reset"/> belong to one rendering thread and take no lock. Everything else is
/// for control threads. The renderer reads an immutable snapshot of the entries. A processor or callback comes in and
/// goes out by a 5 ms fade between its input and its output, so a removed one stays in the snapshot until it has faded
/// out. A removed processor is disposed only once a block has been finished with a newer snapshot and no fade still
/// running, or while nothing is rendering.
/// </summary>
internal sealed class AudioPipeline(AudioFormat format, int maximumBlockSize) : IAudioPipeline, IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<Entry> _active = [];
    private readonly List<Entry> _retired = [];
    private readonly int _fadeFrames = Math.Max(1, format.SampleRate / 200); // 5 ms
    private readonly float[] _dry = new float[maximumBlockSize * format.Channels]; // rendering thread only
    private Snapshot _snapshot = new([], 0);
    private Entry? _failed; // entries that threw and have not been taken yet, newest first
    private long _renderedVersion;
    private long _sequence;
    private int _updates; // Update calls running; nothing is published until the outermost one ends
    private bool _disposed;

    public IAudioRegistration Register(
        AudioPipelineStage stage,
        AudioProcessingCallback callback,
        AudioProcessingPriority priority = AudioProcessingPriority.Normal) => Register(stage, callback, (int)priority);

    public IAudioRegistration Register(AudioPipelineStage stage, AudioProcessingCallback callback, int priority)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return Add(stage, priority, callback, null, null);
    }

    public IAudioRegistration Register(
        AudioPipelineStage stage,
        IAudioProcessor processor,
        AudioProcessingPriority priority = AudioProcessingPriority.Normal) => Register(stage, processor, (int)priority);

    public IAudioRegistration Register(AudioPipelineStage stage, IAudioProcessor processor, int priority)
    {
        ArgumentNullException.ThrowIfNull(processor);
        return Add(stage, priority, null, processor, null);
    }

    public IAudioRegistration RegisterTap(
        AudioPipelineStage stage,
        AudioTapCallback tap,
        AudioProcessingPriority priority = AudioProcessingPriority.Normal) => RegisterTap(stage, tap, (int)priority);

    public IAudioRegistration RegisterTap(AudioPipelineStage stage, AudioTapCallback tap, int priority)
    {
        ArgumentNullException.ThrowIfNull(tap);
        return Add(stage, priority, null, null, tap);
    }

    public void Update(Action changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            Entry[] active = [.. _active];
            var retired = _retired.Count;
            _updates++;
            try
            {
                changes();
            }
            catch
            {
                _active.Clear();
                _active.AddRange(active);
                _retired.RemoveRange(retired, _retired.Count - retired);
                throw;
            }
            finally
            {
                _updates--;
                Publish();
            }
        }
    }

    /// <summary>Rendering thread. Runs the chain over one block; <c>context.Stage</c> is set per entry.</summary>
    /// <param name="atOnce">
    /// The block does not follow on from audio that is heard, so entries added and removed since the last one need no
    /// fade.
    /// </param>
    public void Process(Span<float> samples, in AudioProcessingContext context, bool atOnce = false)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        var settled = true;

        foreach (var (entry, leaving) in snapshot.Slots)
        {
            var target = leaving ? 0 : _fadeFrames;
            if (atOnce)
                entry.Mix = target;

            if (entry.IsBypassed || (leaving && entry.Mix == 0))
                continue;

            var fading = entry.Mix != target;
            if (fading)
                samples.CopyTo(_dry);

            var own = context with { Stage = entry.Stage };
            try
            {
                if (entry.Tap is { } tap)
                    tap(samples, in own);
                else if (entry.Processor is { } processor)
                    processor.Process(samples, in own);
                else
                    entry.Callback!(samples, in own);
            }
            catch (Exception exception)
            {
                Fail(entry, exception);
                if (entry.Tap is null)
                    samples.Clear(); // half-processed audio could be anything

                continue;
            }

            if (fading)
            {
                Blend(entry, target, samples);
                settled &= entry.Mix == target;
            }
        }

        if (settled)
            Volatile.Write(ref _renderedVersion, snapshot.Version);
    }

    /// <summary>
    /// Rendering thread. Resets every processor after a discontinuity, except those on their way out: the next block
    /// drops them.
    /// </summary>
    public void Reset()
    {
        foreach (var (entry, leaving) in Volatile.Read(ref _snapshot).Slots)
        {
            if (leaving || entry.IsBypassed || entry.Processor is not { } processor)
                continue;

            try
            {
                processor.Reset();
            }
            catch (Exception exception)
            {
                Fail(entry, exception);
            }
        }
    }

    /// <summary>
    /// Moves the entry's mix a step per frame towards <paramref name="target"/> and blends its output, in
    /// <paramref name="samples"/>, with its input, in <see cref="_dry"/>.
    /// </summary>
    private void Blend(Entry entry, int target, Span<float> samples)
    {
        var channels = format.Channels;
        var step = Math.Sign(target - entry.Mix);

        for (var start = 0; start < samples.Length; start += channels)
        {
            if (entry.Mix != target)
                entry.Mix += step;

            var amount = (float)entry.Mix / _fadeFrames;
            for (var i = start; i < start + channels; i++)
                samples[i] = _dry[i] + (samples[i] - _dry[i]) * amount;
        }
    }

    /// <summary>
    /// What the processors that are registered and still called delay the sound by, in frames. Any thread, and no lock: it
    /// reads the published chain. One that has been removed no longer counts, though it fades out for a few milliseconds.
    /// </summary>
    public int LatencyFrames
    {
        get
        {
            long total = 0;
            foreach (var (entry, leaving) in Volatile.Read(ref _snapshot).Slots)
            {
                if (!leaving && !entry.IsBypassed)
                    total += entry.LatencyFrames;
            }

            return (int)Math.Min(total, int.MaxValue);
        }
    }

    /// <summary>Entries still registered that threw and are no longer called.</summary>
    public int BypassedCount
    {
        get
        {
            lock (_gate)
                return _active.Count(entry => entry.IsBypassed);
        }
    }

    /// <summary>
    /// Control thread. What entries threw while processing or resetting since the last call, oldest first, each once,
    /// also when the entry has been removed since.
    /// </summary>
    public IReadOnlyList<Exception> TakeFailures()
    {
        var entry = Interlocked.Exchange(ref _failed, null);
        if (entry is null)
            return [];

        List<Exception> failures = [];
        for (; entry is not null; entry = entry.NextFailed)
            failures.Add(entry.Failure!);

        failures.Reverse();
        return failures;
    }

    /// <summary>
    /// Rendering thread, once per entry (a bypassed entry is not called again). Links the entry into a list without a
    /// lock or an allocation.
    /// </summary>
    private void Fail(Entry entry, Exception exception)
    {
        entry.Fail(exception);

        Entry? head;
        do
        {
            head = Volatile.Read(ref _failed);
            entry.NextFailed = head;
        }
        while (Interlocked.CompareExchange(ref _failed, entry, head) != head);
    }

    /// <summary>
    /// Control thread. Disposes removed processors the renderer can no longer reach. Does nothing while another thread
    /// is changing the chain: the engine calls this holding its command lock, which must not wait for that.
    /// </summary>
    /// <param name="quiescent">
    /// Nothing is rendering, nothing starts before this returns, and what plays next does not follow on from what
    /// played before: a removed entry is dropped without its fade.
    /// </param>
    public void Collect(bool quiescent = false)
    {
        List<Entry> ready = [];

        if (!_gate.TryEnter())
            return;

        try
        {
            var rendered = Volatile.Read(ref _renderedVersion);
            _retired.RemoveAll(entry =>
            {
                if (!quiescent && rendered < entry.RemovedInVersion)
                    return false;

                ready.Add(entry);
                return true;
            });

            // So that no later block can find them, whatever is left of their fade.
            if (ready.Count > 0)
                Publish();
        }
        finally
        {
            _gate.Exit();
        }

        foreach (var entry in ready)
            entry.DisposeProcessor();
    }

    /// <summary>Disposes every processor. Nothing may be rendering.</summary>
    public void Dispose()
    {
        List<Entry> all;

        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            all = [.. _active, .. _retired];
            _active.Clear();
            _retired.Clear();
            Publish();
        }

        foreach (var entry in all)
            entry.DisposeProcessor();
    }

    private Entry Add(
        AudioPipelineStage stage,
        int priority,
        AudioProcessingCallback? callback,
        IAudioProcessor? processor,
        AudioTapCallback? tap)
    {
        if (!Enum.IsDefined(stage))
            throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unknown pipeline stage.");

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (processor is not null)
            {
                if (_active.Concat(_retired).Any(e => ReferenceEquals(e.Processor, processor)))
                    throw new InvalidOperationException("This processor instance is already registered.");

                processor.Prepare(format, maximumBlockSize);
                WarmUp(stage, processor);
            }

            // A tap changes nothing, so it has nothing to fade in.
            var entry = new Entry(this, stage, priority, _sequence++, callback, processor, tap)
            {
                Mix = tap is null ? 0 : _fadeFrames,
                LatencyFrames = Math.Max(0, processor?.LatencyFrames ?? 0),
            };
            _active.Add(entry);
            Publish();
            return entry;
        }
    }

    // So that the JIT compiles Process, Reset and what they call here rather than in the audio callback.
    private void WarmUp(AudioPipelineStage stage, IAudioProcessor processor)
    {
        // Generation 0 is never a real one.
        var context = new AudioProcessingContext(format.SampleRate, format.Channels, maximumBlockSize, 0, 0, stage, true);
        processor.Process(new float[maximumBlockSize * format.Channels], in context);
        processor.Reset();
    }

    private void Remove(Entry entry)
    {
        lock (_gate)
        {
            if (!_active.Remove(entry))
                return;

            if (entry.Tap is null)
            {
                entry.RemovedInVersion = _snapshot.Version + 1; // the first snapshot that has it leaving
                _retired.Add(entry);
            }

            Publish();
        }
    }

    private void Publish()
    {
        if (_updates > 0)
            return;

        Slot[] slots =
        [
            .. _active.Select(entry => new Slot(entry, false)),
            .. _retired.Select(entry => new Slot(entry, true)),
        ];
        Array.Sort(slots, static (a, b) => (a.Entry.Stage, a.Entry.Priority, a.Entry.Sequence)
            .CompareTo((b.Entry.Stage, b.Entry.Priority, b.Entry.Sequence)));
        Volatile.Write(ref _snapshot, new Snapshot(slots, _snapshot.Version + 1));
    }

    private readonly record struct Slot(Entry Entry, bool Leaving);

    private sealed class Snapshot(Slot[] slots, long version)
    {
        public Slot[] Slots { get; } = slots;
        public long Version { get; } = version;
    }

    private sealed class Entry(
        AudioPipeline owner,
        AudioPipelineStage stage,
        int priority,
        long sequence,
        AudioProcessingCallback? callback,
        IAudioProcessor? processor,
        AudioTapCallback? tap) : IAudioRegistration
    {
        private Exception? _failure;
        private volatile bool _bypassed;

        public AudioPipelineStage Stage { get; } = stage;
        public int Priority { get; } = priority;
        public long Sequence { get; } = sequence;
        public AudioProcessingCallback? Callback { get; } = callback;
        public IAudioProcessor? Processor { get; } = processor;
        public AudioTapCallback? Tap { get; } = tap;
        public long RemovedInVersion { get; set; }

        /// <summary>What the processor said after <see cref="IAudioProcessor.Prepare"/>.</summary>
        public int LatencyFrames { get; init; }

        /// <summary>Rendering thread, once published. 0 is the entry's input, the fade length its output.</summary>
        public int Mix { get; set; }

        public Entry? NextFailed { get; set; }

        public bool IsBypassed => _bypassed;
        public Exception? Failure => Volatile.Read(ref _failure);

        public void Fail(Exception exception)
        {
            Volatile.Write(ref _failure, exception);
            _bypassed = true;
        }

        public void DisposeProcessor()
        {
            try
            {
                Processor?.Dispose();
            }
            catch (Exception exception)
            {
                // One processor failing to dispose must not keep the others alive.
                Interlocked.CompareExchange(ref _failure, exception, null);
            }
        }

        public void Dispose() => owner.Remove(this);
    }
}
