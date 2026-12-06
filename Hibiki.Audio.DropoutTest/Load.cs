using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace Hibiki.Audio.DropoutTest;

/// <summary>
/// An app's worth of GC pressure: a large live heap of linked objects that keeps changing (so collections have real
/// work and objects reach generation 2), short-lived garbage, and large arrays for the large object heap. The default,
/// concurrent GC is left to do its own collections; <see cref="ForceCompactions"/> adds blocking ones.
/// </summary>
internal sealed class Load : IDisposable
{
    private sealed class Node
    {
        public Node? Next;
        public readonly byte[] Data = new byte[48];
    }

    private const int ChunkSize = 100_000;

    private readonly Node[][] _live;
    private readonly List<Thread> _threads = [];
    private volatile bool _stopping;
    private long _sink;

    public Load(int heapMegabytes, int threads, int churnMegabytesPerSecond, int mutationsPerSecond)
    {
        // One node and its array take about 100 bytes.
        var chunks = Math.Max(1, (int)(heapMegabytes * 1024L * 1024 / 100 / ChunkSize));
        _live = new Node[chunks][];
        for (var c = 0; c < chunks; c++)
        {
            _live[c] = new Node[ChunkSize];
            for (var i = 0; i < ChunkSize; i++)
                _live[c][i] = new Node { Next = i > 0 ? _live[c][i - 1] : null };
        }

        for (var t = 0; t < threads; t++)
        {
            var seed = t + 1;
            var thread = new Thread(() => Churn(seed, churnMegabytesPerSecond, mutationsPerSecond)) { IsBackground = true, Name = $"gate load {t}" };
            _threads.Add(thread);
            thread.Start();
        }
    }

    public int LiveNodes => _live.Length * ChunkSize;

    /// <summary>Every <paramref name="interval"/>, a blocking, compacting collection of everything.</summary>
    public void ForceCompactions(TimeSpan interval, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            if (cancellation.WaitHandle.WaitOne(interval))
                return;

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
    }

    public void Dispose()
    {
        _stopping = true;
        foreach (var thread in _threads)
            thread.Join();
    }

    private void Churn(int seed, int megabytesPerSecond, int mutationsPerSecond)
    {
        var random = new Random(seed);
        var recent = new object[64];
        var largeRing = new byte[8][];
        var clock = Stopwatch.StartNew();
        var start = GC.GetAllocatedBytesForCurrentThread();
        long largeCounter = 0;
        long mutations = 0;

        while (!_stopping)
        {
            // The live heap changes: new nodes replace old ones and point into old chunks, which is what makes
            // young collections look through the old heap (every such write dirties a card).
            while (mutations < clock.Elapsed.TotalSeconds * mutationsPerSecond)
            {
                var chunk = _live[random.Next(_live.Length)];
                var other = _live[random.Next(_live.Length)];
                chunk[random.Next(ChunkSize)] = new Node { Next = other[random.Next(ChunkSize)] };
                mutations++;
            }

            // Short-lived garbage of mixed sizes, a few kept for a while so some of it survives a generation 0.
            for (var n = 0; n < 40; n++)
            {
                var garbage = new byte[random.Next(64, 4096)];
                garbage[0] = (byte)n;
                recent[random.Next(recent.Length)] = garbage;
            }

            // Now and then a large array, which lives on the large object heap and brings generation 2 collections.
            if (++largeCounter % 20 == 0)
                largeRing[random.Next(largeRing.Length)] = new byte[random.Next(100_000, 600_000)];

            _sink += recent[random.Next(recent.Length)] is byte[] kept ? kept.Length : 0;

            // Hold the rate: as many megabytes per second as asked for.
            var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            var ahead = allocated / (megabytesPerSecond * 1024.0 * 1024.0) - clock.Elapsed.TotalSeconds;
            if (ahead > 0.001)
                Thread.Sleep(1);
        }

        Interlocked.Add(ref _sink, 0);
    }
}

/// <summary>How long the garbage collector suspended the application's threads each time, from the runtime's own events.</summary>
internal sealed class PauseListener : EventListener
{
    private readonly object _gate = new();
    private readonly List<double> _pausesMs = [];
    private long _suspendedAt;

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1); // GC
    }

    protected override void OnEventWritten(EventWrittenEventArgs data)
    {
        switch (data.EventName)
        {
            case "GCSuspendEEBegin_V1":
                _suspendedAt = data.TimeStamp.Ticks;
                break;
            case "GCRestartEEEnd_V1" when _suspendedAt != 0:
                var milliseconds = (data.TimeStamp.Ticks - _suspendedAt) / (double)TimeSpan.TicksPerMillisecond;
                _suspendedAt = 0;
                lock (_gate)
                    _pausesMs.Add(milliseconds);
                break;
        }
    }

    public void Reset()
    {
        lock (_gate)
            _pausesMs.Clear();
    }

    public PauseSummary Summarise()
    {
        double[] pauses;
        lock (_gate)
            pauses = [.. _pausesMs];

        if (pauses.Length == 0)
            return new PauseSummary(0, 0, 0, 0, 0, 0, 0);

        Array.Sort(pauses);
        return new PauseSummary(
            pauses.Length,
            pauses[^1],
            pauses[(int)(pauses.Length * 0.99)],
            pauses[pauses.Length / 2],
            pauses.Count(p => p > 5),
            pauses.Count(p => p > 10),
            pauses.Count(p => p > 20));
    }
}

internal readonly record struct PauseSummary(int Count, double MaxMs, double P99Ms, double MedianMs, int Over5Ms, int Over10Ms, int Over20Ms);
