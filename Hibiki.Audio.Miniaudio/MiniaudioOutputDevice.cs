using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Hibiki.Audio.Backends;
using Hibiki.Audio.Miniaudio.Interop;

namespace Hibiki.Audio.Miniaudio;

internal sealed unsafe class MiniaudioOutputDevice : IAudioOutputDevice
{
    private readonly ContextHandle _context;
    private readonly DeviceHandle _device;
    private readonly IAudioRenderer _renderer;
    private readonly int _channels;
    private GCHandle _self;
    private bool _contextReferenced;
    private bool _disposed;
    private Exception? _renderFailure;
    private readonly string _openedAs;
    private readonly AudioFormat _openedFormat;

    public MiniaudioOutputDevice(ContextHandle context, string? deviceId, AudioFormat format, int periodFrames, int periods, IAudioRenderer renderer)
    {
        _context = context;
        _renderer = renderer;
        _channels = format.Channels;

        // The audio system must outlive the device, whatever order they are disposed in.
        _context.DangerousAddRef(ref _contextReferenced);
        _self = GCHandle.Alloc(this);

        try
        {
            var id = string.IsNullOrEmpty(deviceId) ? null : Encoding.UTF8.GetBytes(deviceId + '\0');
            DeviceHandle device;
            fixed (byte* idPointer = id)
            {
                var config = new DeviceConfig
                {
                    DeviceId = idPointer,
                    SampleRate = (uint)format.SampleRate,
                    Channels = (uint)format.Channels,
                    PeriodFrames = (uint)periodFrames,
                    Periods = (uint)periods,
                    DataCallback = &OnData,
                    NotifyCallback = &OnNotify,
                    User = (void*)GCHandle.ToIntPtr(_self),
                };
                MiniaudioOutputBackend.Check(NativeMethods.CreateDevice(_context, in config, out device), "open the output device");
            }

            _device = device;
            NativeMethods.GetDeviceInfo(_device, out var info);
            AudioSystem = MiniaudioOutputBackend.Text(info.Backend, 32);
            _openedAs = MiniaudioOutputBackend.Text(info.Name, NativeMethods.NameCapacity);
            _openedFormat = new AudioFormat((int)info.SampleRate, (int)info.Channels);
            PeriodFrames = (int)info.PeriodFrames;
            Periods = (int)info.Periods;
            LatencyFrames = (int)Math.Min(int.MaxValue, (long)Periods * PeriodFrames * format.SampleRate / Math.Max(1, _openedFormat.SampleRate));
        }
        catch
        {
            _self.Free();
            _context.DangerousRelease();
            throw;
        }
    }

    public string AudioSystem { get; }

    // Asked each time: an audio system can move a stream to another device under us.
    public string Name
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return NativeMethods.GetDeviceInfo(_device, out var info) == 0
                ? MiniaudioOutputBackend.Text(info.Name, NativeMethods.NameCapacity)
                : _openedAs;
        }
    }

    // Asked each time too: the device it was moved to may run at another rate.
    public AudioFormat DeviceFormat
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return NativeMethods.GetDeviceInfo(_device, out var info) == 0
                ? new AudioFormat((int)info.SampleRate, (int)info.Channels)
                : _openedFormat;
        }
    }

    public int PeriodFrames { get; }

    public int Periods { get; }

    public int LatencyFrames { get; }

    public event EventHandler<AudioDeviceNotificationEventArgs>? Notified;

    /// <summary>What the renderer last threw, if it ever did. The callback went on with silence.</summary>
    internal Exception? RenderFailure => Volatile.Read(ref _renderFailure);

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MiniaudioOutputBackend.Check(NativeMethods.StartDevice(_device), "start the output device");
    }

    public void Stop()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        MiniaudioOutputBackend.Check(NativeMethods.StopDevice(_device), "stop the output device");
    }

    public AudioOutputStats GetStats()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeMethods.GetDeviceStats(_device, out var stats);
        return new AudioOutputStats(
            (long)stats.Callbacks,
            (long)stats.Frames,
            (long)stats.LateCallbacks,
            Nanoseconds(stats.MaxGapNs),
            Nanoseconds(stats.MaxCallbackNs),
            Nanoseconds(stats.BufferNs));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // Destroying the native device returns once no callback runs, so only then can what they use be let go.
        _device.Dispose();
        _self.Free();
        _context.DangerousRelease();
    }

    private static TimeSpan Nanoseconds(ulong value) => TimeSpan.FromTicks((long)(value / 100));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnData(void* user, float* output, uint frameCount)
    {
        var device = (MiniaudioOutputDevice)GCHandle.FromIntPtr((nint)user).Target!;
        var samples = new Span<float>(output, checked((int)frameCount * device._channels));

        try
        {
            device._renderer.Render(samples);
        }
        catch (Exception exception)
        {
            // Nothing may cross back into native code.
            samples.Clear();
            Volatile.Write(ref device._renderFailure, exception);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNotify(void* user, int kind)
    {
        var device = (MiniaudioOutputDevice)GCHandle.FromIntPtr((nint)user).Target!;

        try
        {
            device.Notified?.Invoke(device, new AudioDeviceNotificationEventArgs((AudioDeviceNotification)kind));
        }
        catch
        {
            // A handler that throws must not take the audio system's thread with it.
        }
    }
}
