using System.Diagnostics;

namespace Hibiki.Audio.DropoutTest;

/// <summary>The highest figures seen while sampling, in bytes.</summary>
/// <param name="HeapBytes">The managed heap after the latest collection (<c>GCMemoryInfo.HeapSizeBytes</c>).</param>
/// <param name="CommittedBytes">Memory the GC had committed.</param>
/// <param name="FragmentedBytes">Free space between live objects, all generations.</param>
/// <param name="LohBytes">The large object heap after the collection.</param>
/// <param name="LohFragmentedBytes">Free space inside the large object heap.</param>
/// <param name="Gen2Bytes">Generation 2 after the collection.</param>
/// <param name="Gen2FragmentedBytes">Free space inside generation 2.</param>
/// <param name="PinnedObjects">Pinned objects at the latest collection.</param>
/// <param name="WorkingSetBytes">The process's working set.</param>
/// <param name="PrivateBytes">The process's private memory (includes the native ring, when used).</param>
internal readonly record struct HeapFigures(
    long HeapBytes,
    long CommittedBytes,
    long FragmentedBytes,
    long LohBytes,
    long LohFragmentedBytes,
    long Gen2Bytes,
    long Gen2FragmentedBytes,
    long PinnedObjects,
    long WorkingSetBytes,
    long PrivateBytes);

/// <summary>Samples the garbage collector's own memory report twice a second and keeps the peaks.</summary>
internal sealed class HeapSampler : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Thread _thread;
    private HeapFigures _peak;
    private HeapFigures _latest;

    public HeapSampler()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "heap sampler" };
        _thread.Start();
    }

    public void Reset()
    {
        lock (_gate)
        {
            _peak = default;
            _latest = default;
        }

        Sample();
    }

    /// <summary>The highest of every figure since <see cref="Reset"/>, and the last reading.</summary>
    public (HeapFigures Peak, HeapFigures Latest) Read()
    {
        Sample();
        lock (_gate)
            return (_peak, _latest);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread.Join();
        _stop.Dispose();
        _process.Dispose();
    }

    private void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            Sample();
            _stop.Token.WaitHandle.WaitOne(500);
        }
    }

    private static long Generation(ReadOnlySpan<GCGenerationInfo> generations, int index, bool fragmentation) =>
        generations.Length > index ? (fragmentation ? generations[index].FragmentationAfterBytes : generations[index].SizeAfterBytes) : 0;

    private void Sample()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var generations = info.GenerationInfo;

        lock (_gate)
        {
            _process.Refresh();
            var latest = new HeapFigures(
                info.HeapSizeBytes,
                info.TotalCommittedBytes,
                info.FragmentedBytes,
                Generation(generations, 3, false),
                Generation(generations, 3, true),
                Generation(generations, 2, false),
                Generation(generations, 2, true),
                info.PinnedObjectsCount,
                _process.WorkingSet64,
                _process.PrivateMemorySize64);

            _latest = latest;
            _peak = new HeapFigures(
                Math.Max(_peak.HeapBytes, latest.HeapBytes),
                Math.Max(_peak.CommittedBytes, latest.CommittedBytes),
                Math.Max(_peak.FragmentedBytes, latest.FragmentedBytes),
                Math.Max(_peak.LohBytes, latest.LohBytes),
                Math.Max(_peak.LohFragmentedBytes, latest.LohFragmentedBytes),
                Math.Max(_peak.Gen2Bytes, latest.Gen2Bytes),
                Math.Max(_peak.Gen2FragmentedBytes, latest.Gen2FragmentedBytes),
                Math.Max(_peak.PinnedObjects, latest.PinnedObjects),
                Math.Max(_peak.WorkingSetBytes, latest.WorkingSetBytes),
                Math.Max(_peak.PrivateBytes, latest.PrivateBytes));
        }
    }
}
