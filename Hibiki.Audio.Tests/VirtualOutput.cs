using Hibiki.Audio.Backends;

namespace Hibiki.Audio.Tests;

/// <summary>An output backend with no hardware: its device calls the renderer from a thread of its own, faster than real time.</summary>
internal sealed class VirtualOutputBackend : IAudioOutputBackend
{
    public VirtualOutputDevice? Device { get; private set; }

    /// <summary>The id asked for by each successful open, in order.</summary>
    public List<string?> Opened { get; } = [];

    /// <summary>An id that cannot be opened, as of a device that has been unplugged.</summary>
    public string? Missing { get; set; }

    public bool Disposed { get; private set; }

    public bool FailOpen { get; set; }

    /// <summary>What devices opened from now on run at; the format asked for when null.</summary>
    public AudioFormat? RunsAt { get; set; }

    /// <summary>An id that opens but will not start.</summary>
    public string? Unstartable { get; set; }

    public IReadOnlyList<AudioDeviceInfo> GetDevices() => [new AudioDeviceInfo("", "Virtual", true)];

    public IAudioOutputDevice Open(string? deviceId, AudioFormat format, int periodFrames, IAudioRenderer renderer)
    {
        if (FailOpen || (deviceId is not null && deviceId == Missing))
            throw new AudioBackendException("No device.");

        Opened.Add(deviceId);
        return Device = new VirtualOutputDevice(format, periodFrames, renderer)
        {
            Name = deviceId ?? "Virtual",
            DeviceFormat = RunsAt ?? format,
            FailStart = deviceId is not null && deviceId == Unstartable,
        };
    }

    public void Dispose() => Disposed = true;
}

internal sealed class VirtualOutputDevice(AudioFormat format, int periodFrames, IAudioRenderer renderer) : IAudioOutputDevice
{
    private readonly object _gate = new();
    private readonly List<float> _captured = [];
    private Thread? _thread;
    private volatile bool _stop;
    private int _starts;
    private int _stops;

    public bool FailStart { get; set; }

    private volatile bool _stalled;

    /// <summary>Started, but no longer asking for audio: what a dead device looks like.</summary>
    public bool Stalled
    {
        get => _stalled;
        set => _stalled = value;
    }

    public bool Disposed { get; private set; }

    public bool Running => _thread is not null;

    public int Starts => Volatile.Read(ref _starts);

    public int Stops => Volatile.Read(ref _stops);

    /// <summary>Everything the renderer produced while the device ran (interleaved).</summary>
    public float[] Captured()
    {
        lock (_gate)
            return [.. _captured];
    }

    public string AudioSystem => "Virtual";

    public string Name { get; init; } = "Virtual";

    public AudioFormat DeviceFormat { get; init; }

    public int PeriodFrames => periodFrames;

    public int Periods => 3;

    public int LatencyFrames => periodFrames * 3;

    public event EventHandler<AudioDeviceNotificationEventArgs>? Notified;

    public void Notify(AudioDeviceNotification kind) => Notified?.Invoke(this, new AudioDeviceNotificationEventArgs(kind));

    public void Start()
    {
        if (FailStart)
            throw new AudioBackendException("The device would not start.");

        if (_thread is not null)
            return;

        _stop = false;
        Interlocked.Increment(ref _starts);
        _thread = new Thread(Run) { IsBackground = true, Name = "Virtual output" };
        _thread.Start();
    }

    public void Stop()
    {
        var thread = _thread;
        if (thread is null)
            return;

        _stop = true;
        thread.Join();
        _thread = null;
        Interlocked.Increment(ref _stops);
    }

    /// <summary>What <see cref="GetStats"/> reports: a virtual device measures nothing itself.</summary>
    public AudioOutputStats Stats { get; set; }

    public AudioOutputStats GetStats() => Stats;

    public void Dispose()
    {
        Stop();
        Disposed = true;
    }

    private void Run()
    {
        var block = new float[periodFrames * format.Channels];
        while (!_stop)
        {
            for (var i = 0; i < 4 && !_stop && !_stalled; i++)
            {
                renderer.Render(block);
                lock (_gate)
                    _captured.AddRange(block);
            }

            // Not shorter: where this is exact, the device outruns the decoder thread and the ring runs dry.
            Thread.Sleep(10);
        }
    }
}
