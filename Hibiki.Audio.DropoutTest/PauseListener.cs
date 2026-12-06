using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace Hibiki.Audio.DropoutTest;

/// <summary>One time the garbage collector suspended the application's threads, with what it was doing.</summary>
/// <param name="At">Time since the listener was last reset.</param>
/// <param name="Milliseconds">From the start of the suspension to the threads running again.</param>
/// <param name="Generation">The oldest generation collected.</param>
/// <param name="Type">0 blocking, 1 background, 2 foreground (young collection during a background one).</param>
/// <param name="CpuMilliseconds">Processor time the whole process used during the pause: close to the pause for real GC work, near zero when the process was simply stalled.</param>
/// <param name="MemoryLoadPercent">How full the machine's memory was at the last collection.</param>
internal sealed record PauseRecord(
    TimeSpan At,
    double Milliseconds,
    int Generation,
    int Type,
    int Reason,
    double CpuMilliseconds,
    int MemoryLoadPercent,
    bool Compacted);

/// <summary>How long the garbage collector suspended the application's threads each time, from the runtime's own events.</summary>
internal sealed class PauseListener : EventListener
{
    private const double RecordedAboveMilliseconds = 5;

    private readonly object _gate = new();
    private readonly List<double> _pausesMs = [];
    private readonly List<PauseRecord> _records = [];
    private readonly Process _process = Process.GetCurrentProcess();
    private long _origin = Stopwatch.GetTimestamp();
    private long _suspendedAt;
    private TimeSpan _cpuAtSuspend;
    private int _generation;
    private int _type;
    private int _reason;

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
                _process.Refresh();
                _cpuAtSuspend = _process.TotalProcessorTime;
                break;
            case "GCStart_V2":
                _generation = Payload(data, "Depth");
                _reason = Payload(data, "Reason");
                _type = Payload(data, "Type");
                break;
            case "GCRestartEEEnd_V1" when _suspendedAt != 0:
                var milliseconds = (data.TimeStamp.Ticks - _suspendedAt) / (double)TimeSpan.TicksPerMillisecond;
                _suspendedAt = 0;
                _process.Refresh();
                var cpu = (_process.TotalProcessorTime - _cpuAtSuspend).TotalMilliseconds;
                var info = GC.GetGCMemoryInfo(GCKind.Any);
                var load = info.TotalAvailableMemoryBytes > 0 ? (int)(info.MemoryLoadBytes * 100 / info.TotalAvailableMemoryBytes) : 0;
                var at = Stopwatch.GetElapsedTime(_origin);
                lock (_gate)
                {
                    _pausesMs.Add(milliseconds);
                    if (milliseconds > RecordedAboveMilliseconds)
                        _records.Add(new PauseRecord(at, milliseconds, _generation, _type, _reason, cpu, load, info.Compacted));
                }

                break;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _pausesMs.Clear();
            _records.Clear();
            _origin = Stopwatch.GetTimestamp();
        }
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

    /// <summary>The pauses longer than <paramref name="aboveMilliseconds"/>, in the order they happened.</summary>
    public PauseRecord[] Longer(double aboveMilliseconds)
    {
        lock (_gate)
            return [.. _records.Where(r => r.Milliseconds > aboveMilliseconds)];
    }

    private static int Payload(EventWrittenEventArgs data, string name)
    {
        var index = data.PayloadNames?.IndexOf(name) ?? -1;
        return index >= 0 && data.Payload?[index] is { } value ? Convert.ToInt32(value) : -1;
    }
}

internal readonly record struct PauseSummary(int Count, double MaxMs, double P99Ms, double MedianMs, int Over5Ms, int Over10Ms, int Over20Ms);
