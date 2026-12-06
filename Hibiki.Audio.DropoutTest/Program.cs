using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.DropoutTest;
using Hibiki.Audio.Miniaudio;

const string usage = """
    Hibiki.Audio.DropoutTest: does C# audio processing in the device callback survive garbage collections?

      --minutes <n>         length of the measured run (default 10)
      --warmup <seconds>    run first so the code is JIT-compiled (default 5)
      --forced-minutes <n>  afterwards, a run with forced blocking compacting collections, reported but not part of
                            the verdict (default 0 = skip)
      --device <id>         output device id (see --list); default is the system default
      --list                list the output devices and exit
      --volume <x>          output volume; 0 is silent and does the same work (default 0)
      --heap-mb <n>         live heap of the load (default 300)
      --load-threads <n>    threads that allocate (default 2)
      --churn-mb <n>        allocation rate of each load thread in MB/s (default 100)
      --mutations <n>       old objects each load thread replaces per second; each write makes young collections
                            look through the old heap, so this is what lengthens pauses (default 20000)
      --periods <n>         periods of 512 frames in the device buffer (default: the backend's, 6, so 64 ms at 48 kHz)
      --summary-file <path> append one JSON line per measured or forced run (for scripts)
      --label <text>        a name for the run, copied into the summary line
      --native-buffers      keep the ring's samples in unmanaged memory (NativeMemory) instead of a managed array
      --no-large            leave out the load's large (over 85 KB, large object heap) arrays
      --latency-mode <m>    set GCSettings.LatencyMode: batch, interactive, lowlatency or sustained (default: the
                            runtime's own, interactive). An experiment, not a recommendation.
      --null                miniaudio's null device instead of a real one (to try the tool without sound hardware)

    Exit code 0: no dropouts. 1: dropouts. 2: it could not run.
    """;

var minutes = 10.0;
var warmup = 5.0;
var forcedMinutes = 0.0;
string? deviceId = null;
var list = false;
var volume = 0f;
var heapMegabytes = 300;
var loadThreads = 2;
var churn = 100;
var mutations = 20_000;
var largeObjects = true;
var storage = SampleStorage.Managed;
var periods = MiniaudioOutputBackend.DefaultPeriods;
string? summaryFile = null;
var label = "";
GCLatencyMode? latencyMode = null;
var useNull = false;

try
{
    for (var i = 0; i < args.Length; i++)
    {
        string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
        double Number() => double.Parse(Value(), CultureInfo.InvariantCulture);

        switch (args[i])
        {
            case "--minutes": minutes = Number(); break;
            case "--warmup": warmup = Number(); break;
            case "--forced-minutes": forcedMinutes = Number(); break;
            case "--device": deviceId = Value(); break;
            case "--list": list = true; break;
            case "--volume": volume = (float)Number(); break;
            case "--heap-mb": heapMegabytes = (int)Number(); break;
            case "--load-threads": loadThreads = (int)Number(); break;
            case "--churn-mb": churn = (int)Number(); break;
            case "--mutations": mutations = (int)Number(); break;
            case "--no-large": largeObjects = false; break;
            case "--native-buffers": storage = SampleStorage.Native; break;
            case "--periods": periods = (int)Number(); break;
            case "--summary-file": summaryFile = Value(); break;
            case "--label": label = Value(); break;
            case "--latency-mode":
                latencyMode = Value().ToLowerInvariant() switch
                {
                    "batch" => GCLatencyMode.Batch,
                    "interactive" => GCLatencyMode.Interactive,
                    "lowlatency" => GCLatencyMode.LowLatency,
                    "sustained" => GCLatencyMode.SustainedLowLatency,
                    var other => throw new ArgumentException($"Unknown latency mode {other}."),
                };
                break;
            case "--null": useNull = true; break;
            case "--help" or "-h" or "-?":
                Console.WriteLine(usage);
                return 0;
            default:
                throw new ArgumentException($"Unknown option {args[i]}.");
        }
    }
}
catch (Exception exception) when (exception is ArgumentException or FormatException)
{
    Console.Error.WriteLine(exception.Message);
    Console.Error.WriteLine(usage);
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    using var backend = useNull ? MiniaudioOutputBackend.CreateNull() : MiniaudioOutputBackend.Create();
    backend.Periods = periods;

    if (list)
    {
        foreach (var device in backend.GetDevices())
            Console.WriteLine($"{(device.IsDefault ? "(default) " : "")}{device.Name}\n    {device.Id}");

        return 0;
    }

    Console.WriteLine($"Runtime {Environment.Version}, {RuntimeInformationDescription()}, {Environment.ProcessorCount} logical processors");
    if (latencyMode is { } mode)
        GCSettings.LatencyMode = mode;

    Console.WriteLine($"GC: {(GCSettings.IsServerGC ? "server" : "workstation")}, latency mode {GCSettings.LatencyMode}{(latencyMode is null ? " (the runtime's default)" : " (set by --latency-mode)")}, " +
                      $"concurrent {AppContext.GetData("System.GC.Concurrent") ?? "default"}, heap count {AppContext.GetData("System.GC.HeapCount") ?? "default"}, ring samples {storage}");
    Console.WriteLine("    (the host sets Server GC and the rest: DOTNET_gcServer=1, DOTNET_GCHeapCount, DOTNET_gcConcurrent, or runtimeconfig.json; this tool never does)");
    Console.WriteLine($"Building a live heap of about {heapMegabytes} MB, {loadThreads} load threads at {churn} MB/s and {mutations:N0} replaced old objects per second each, large arrays {(largeObjects ? "on" : "off")} ...");

    var building = Stopwatch.StartNew();
    using var load = new Load(heapMegabytes, loadThreads, churn, mutations, largeObjects);
    Console.WriteLine($"  {load.LiveNodes:N0} live nodes in {building.Elapsed.TotalSeconds:F1} s, managed heap now {GC.GetTotalMemory(false) / 1024 / 1024} MB");

    using var pauses = new PauseListener();
    using var heap = new HeapSampler();

    if (warmup > 0)
    {
        Console.WriteLine($"Warm-up, {warmup:F0} s ...");
        using var warmRig = new GateRig(backend, deviceId, volume, storage);
        warmRig.Start();
        cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(warmup));
    }

    var main = Run("Measured run", TimeSpan.FromMinutes(minutes), forced: null);

    if (forcedMinutes > 0 && !cancellation.IsCancellationRequested)
        Run("Forced blocking compactions (reported, not in the verdict)", TimeSpan.FromMinutes(forcedMinutes), forced: TimeSpan.FromSeconds(3));

    Console.WriteLine();
    Console.WriteLine(main ? "VERDICT: PASS, no dropouts in the measured run." : "VERDICT: FAIL, the measured run had dropouts.");
    return main ? 0 : 1;

    static long Mb(long bytes) => bytes / 1024 / 1024;

    bool Run(string title, TimeSpan length, TimeSpan? forced)
    {
        Console.WriteLine();
        Console.WriteLine($"== {title}: {length.TotalMinutes:F1} min, volume {volume}");

        using var rig = new GateRig(backend, deviceId, volume, storage);
        var device = rig.Device;
        Console.WriteLine($"Device: {device.AudioSystem}, {device.Name}, {device.DeviceFormat.SampleRate} Hz, {device.DeviceFormat.Channels} ch, " +
                          $"{device.PeriodFrames} frames x {device.Periods} periods, estimated latency {device.LatencyFrames * 1000.0 / GateRig.Format.SampleRate:F1} ms");

        pauses.Reset();
        heap.Reset();
        var gc0 = GC.CollectionCount(0);
        var gc1 = GC.CollectionCount(1);
        var gc2 = GC.CollectionCount(2);
        var pauseBefore = GC.GetTotalPauseDuration();

        using var forcedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        Thread? forcedThread = null;
        if (forced is { } interval)
        {
            forcedThread = new Thread(() => load.ForceCompactions(interval, forcedCancellation.Token)) { IsBackground = true };
            forcedThread.Start();
        }

        rig.Start();
        var clock = Stopwatch.StartNew();
        var nextReport = TimeSpan.FromSeconds(10);
        while (clock.Elapsed < length && !cancellation.IsCancellationRequested)
        {
            cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(250));
            if (clock.Elapsed < nextReport)
                continue;

            nextReport += TimeSpan.FromSeconds(10);
            var stats = device.GetStats();
            var summary = pauses.Summarise();
            Console.WriteLine($"  {clock.Elapsed:mm\\:ss}  callbacks {stats.Callbacks,8}  late {stats.LateCallbacks,3}  ring underruns {rig.Renderer.UnderrunEvents,3}  " +
                              $"GC {GC.CollectionCount(0) - gc0}/{GC.CollectionCount(1) - gc1}/{GC.CollectionCount(2) - gc2}  longest pause {summary.MaxMs:F1} ms");
        }

        device.Stop();
        forcedCancellation.Cancel();
        forcedThread?.Join();
        clock.Stop();

        var final = device.GetStats();
        var pauseSummary = pauses.Summarise();
        var underruns = rig.Renderer.UnderrunEvents;
        var failure = rig.Renderer.Failure;
        var interrupted = clock.Elapsed < length;

        Console.WriteLine();
        Console.WriteLine($"  Ran {clock.Elapsed.TotalMinutes:F2} min{(interrupted ? " (interrupted)" : "")}; {final.Callbacks:N0} callbacks, {final.Frames:N0} frames");
        Console.WriteLine($"  Dropouts: {final.LateCallbacks} late callbacks (gap longer than the {final.BufferDuration.TotalMilliseconds:F0} ms device buffer), " +
                          $"{underruns} ring underruns ({rig.Renderer.UnderrunFrames} frames)");
        Console.WriteLine($"  Callbacks: longest gap {final.LongestGap.TotalMilliseconds:F1} ms, longest callback {final.LongestCallback.TotalMilliseconds:F3} ms");
        Console.WriteLine($"  GC: {GC.CollectionCount(0) - gc0} gen0, {GC.CollectionCount(1) - gc1} gen1, {GC.CollectionCount(2) - gc2} gen2; " +
                          $"total pause {(GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds:F0} ms");
        Console.WriteLine($"  Pauses seen by the runtime: {pauseSummary.Count} suspensions, median {pauseSummary.MedianMs:F2} ms, p99 {pauseSummary.P99Ms:F2} ms, " +
                          $"max {pauseSummary.MaxMs:F2} ms; over 5 ms: {pauseSummary.Over5Ms}, over 10 ms: {pauseSummary.Over10Ms}, over 20 ms: {pauseSummary.Over20Ms}");
        var (peakHeap, latestHeap) = heap.Read();
        var reasons = pauses.ByReason();
        Console.WriteLine($"  Heap (peak): managed {Mb(peakHeap.HeapBytes)} MB, committed {Mb(peakHeap.CommittedBytes)} MB, fragmented {Mb(peakHeap.FragmentedBytes)} MB; " +
                          $"LOH {Mb(peakHeap.LohBytes)} MB with {Mb(peakHeap.LohFragmentedBytes)} MB free inside; gen2 {Mb(peakHeap.Gen2Bytes)} MB with {Mb(peakHeap.Gen2FragmentedBytes)} MB free inside; " +
                          $"pinned {peakHeap.PinnedObjects}; working set {Mb(peakHeap.WorkingSetBytes)} MB, private {Mb(peakHeap.PrivateBytes)} MB");
        Console.WriteLine("  Collections by reason (count, longest, total pause): " +
                          string.Join("; ", reasons.Select(r => $"{r.Name} {r.Count}, {r.MaxMs:F1} ms, {r.TotalMs:F0} ms")));
        var slow = pauses.Longer(10);
        if (slow.Length > 0)
        {
            Console.WriteLine("  Pauses over 10 ms (time, length, generation, type 0 blocking/1 background/2 foreground, reason, CPU time the process used meanwhile, machine memory load):");
            foreach (var pause in slow.Take(30))
                Console.WriteLine($"    {pause.At:mm\\:ss\\.f}  {pause.Milliseconds,8:F1} ms  gen{pause.Generation}  type {pause.Type}  reason {pause.Reason}  cpu {pause.CpuMilliseconds,8:F0} ms  memory {pause.MemoryLoadPercent}%  {(pause.Compacted ? "compacted" : "")}");
        }

        if (failure is not null)
            Console.WriteLine($"  The renderer threw: {failure}");

        _ = rig.AnalysisLevel;
        var passed = final.LateCallbacks == 0 && underruns == 0 && failure is null && !interrupted;

        if (summaryFile is not null)
        {
            var line = System.Text.Json.JsonSerializer.Serialize(new
            {
                label,
                phase = forced is null ? "measured" : "forced",
                device = device.Name,
                audioSystem = device.AudioSystem,
                periods = device.Periods,
                periodFrames = device.PeriodFrames,
                bufferMs = Math.Round(final.BufferDuration.TotalMilliseconds, 1),
                largeObjects,
                sampleStorage = storage.ToString(),
                gcServer = GCSettings.IsServerGC,
                gcConcurrent = AppContext.GetData("System.GC.Concurrent")?.ToString() ?? "default",
                gcHeapCount = AppContext.GetData("System.GC.HeapCount")?.ToString() ?? "default",
                logicalProcessors = Environment.ProcessorCount,
                latencyMode = GCSettings.LatencyMode.ToString(),
                minutes = Math.Round(clock.Elapsed.TotalMinutes, 2),
                interrupted,
                callbacks = final.Callbacks,
                lateCallbacks = final.LateCallbacks,
                ringUnderruns = underruns,
                longestGapMs = Math.Round(final.LongestGap.TotalMilliseconds, 1),
                longestCallbackMs = Math.Round(final.LongestCallback.TotalMilliseconds, 1),
                gen0 = GC.CollectionCount(0) - gc0,
                gen1 = GC.CollectionCount(1) - gc1,
                gen2 = GC.CollectionCount(2) - gc2,
                pauseMedianMs = Math.Round(pauseSummary.MedianMs, 2),
                pauseP99Ms = Math.Round(pauseSummary.P99Ms, 2),
                pauseMaxMs = Math.Round(pauseSummary.MaxMs, 2),
                pausesOver10Ms = pauseSummary.Over10Ms,
                pausesOver20Ms = pauseSummary.Over20Ms,
                heapPeakMb = Mb(peakHeap.HeapBytes),
                committedPeakMb = Mb(peakHeap.CommittedBytes),
                fragmentedPeakMb = Mb(peakHeap.FragmentedBytes),
                lohPeakMb = Mb(peakHeap.LohBytes),
                lohFragmentedPeakMb = Mb(peakHeap.LohFragmentedBytes),
                gen2PeakMb = Mb(peakHeap.Gen2Bytes),
                gen2FragmentedPeakMb = Mb(peakHeap.Gen2FragmentedBytes),
                pinnedPeak = peakHeap.PinnedObjects,
                workingSetPeakMb = Mb(peakHeap.WorkingSetBytes),
                privatePeakMb = Mb(peakHeap.PrivateBytes),
                totalPauseMs = Math.Round((GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds, 0),
                reasons = reasons.Select(r => new { r.Name, r.Count, maxMs = Math.Round(r.MaxMs, 1), totalMs = Math.Round(r.TotalMs, 0) }),
                passed,
            });
            File.AppendAllText(summaryFile, line + Environment.NewLine);
        }

        return passed;
    }
}
catch (AudioBackendException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

static string RuntimeInformationDescription() =>
    $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}";
