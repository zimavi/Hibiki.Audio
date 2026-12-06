using System.Runtime.CompilerServices;
using Hibiki.Audio.Backends;
using Hibiki.Audio.Miniaudio;
using Hibiki.Audio.Miniaudio.Interop;

namespace Hibiki.Audio.IntegrationTests;

/// <summary>Runs against miniaudio's null device: the real native library, no sound hardware.</summary>
public class MiniaudioOutputBackendTests
{
    private static readonly AudioFormat Stereo = new(48000, 2);

    private sealed class SineRenderer(int channels) : IAudioRenderer
    {
        private double _phase;
        private long _frames;
        private int _calls;
        private int _largest;
        private readonly long[] _allocated = new long[400];

        public long Frames => Interlocked.Read(ref _frames);
        public int Calls => Volatile.Read(ref _calls);
        public int Largest => Volatile.Read(ref _largest);
        public Exception? Throw { get; set; }

        /// <summary>Bytes the rendering thread allocated between the starts of consecutive callbacks.</summary>
        public long[] AllocationsBetweenCalls()
        {
            var calls = Math.Min(Calls, _allocated.Length);
            return [.. Enumerable.Range(1, calls - 1).Select(i => _allocated[i] - _allocated[i - 1])];
        }

        public void Render(Span<float> output)
        {
            var calls = _calls;
            if (calls < _allocated.Length)
                _allocated[calls] = GC.GetAllocatedBytesForCurrentThread();

            if (Throw is { } exception)
            {
                output.Fill(0.5f); // what is left in the buffer must not be played
                throw exception;
            }

            for (var i = 0; i < output.Length / channels; i++)
            {
                var sample = (float)Math.Sin(_phase) * 0.25f;
                _phase += 2 * Math.PI * 440 / 48000;
                for (var channel = 0; channel < channels; channel++)
                    output[i * channels + channel] = sample;
            }

            Interlocked.Add(ref _frames, output.Length / channels);
            if (output.Length / channels > _largest)
                Volatile.Write(ref _largest, output.Length / channels);

            Volatile.Write(ref _calls, calls + 1);
        }
    }

    [Fact]
    public void The_native_structs_have_the_layout_the_c_header_declares()
    {
        // The sizes of hbk_ma_device_entry, _config, _info and _stats on a 64-bit platform.
        Assert.Equal(900, Unsafe.SizeOf<DeviceEntry>());
        Assert.Equal(48, Unsafe.SizeOf<DeviceConfig>());
        Assert.Equal(304, Unsafe.SizeOf<DeviceInfo>());
        Assert.Equal(48, Unsafe.SizeOf<DeviceStats>());
        Assert.Equal("0.11.26", NativeMethods.MiniaudioVersion());
    }

    [Fact]
    public void The_null_audio_system_lists_one_default_device_with_a_stable_id()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();

        var devices = backend.GetDevices();
        var again = backend.GetDevices();

        var device = Assert.Single(devices);
        Assert.True(device.IsDefault);
        Assert.StartsWith("Null:", device.Id);
        Assert.NotEmpty(device.Name);
        Assert.Equal(device, Assert.Single(again));
    }

    [Fact]
    public void The_number_of_periods_is_configurable_and_checked()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        Assert.Equal(6, MiniaudioOutputBackend.DefaultPeriods);
        Assert.Throws<ArgumentOutOfRangeException>(() => backend.Periods = 1);

        backend.Periods = 4;
        using var device = backend.Open(null, Stereo, 512, new SineRenderer(2));

        Assert.Equal(4, device.Periods);
    }

    [Fact]
    public void A_device_plays_in_real_time_in_whole_callbacks_and_reports_what_it_got()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        var renderer = new SineRenderer(2);

        using var device = backend.Open(null, Stereo, 512, renderer);

        Assert.Equal("Null", device.AudioSystem);
        Assert.NotEmpty(device.Name);
        Assert.True(device.DeviceFormat.SampleRate > 0 && device.DeviceFormat.Channels > 0);
        Assert.Equal(MiniaudioOutputBackend.DefaultPeriods, device.Periods);
        Assert.True(device.PeriodFrames > 0);
        Assert.True(device.LatencyFrames > 0);
        Assert.Equal(0, renderer.Calls); // opened stopped

        device.Start();
        Thread.Sleep(500);
        device.Stop();

        var framesAtStop = renderer.Frames;
        var stats = device.GetStats();
        Assert.InRange(framesAtStop, 6000, 36000); // 0.5 s is 24000 frames; wide bounds for a loaded machine
        Assert.Equal(framesAtStop, stats.Frames);
        Assert.True(stats.Callbacks > 1);
        Assert.True(stats.BufferDuration > TimeSpan.Zero);
        Assert.True(stats.LongestGap > TimeSpan.Zero);
        Assert.True(renderer.Largest > 0);

        Thread.Sleep(100);
        Assert.Equal(framesAtStop, renderer.Frames); // nothing runs once Stop has returned
    }

    [Fact]
    public void A_device_can_be_restarted_and_a_stopped_device_can_be_disposed_again()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        var renderer = new SineRenderer(2);
        var device = backend.Open(null, Stereo, 512, renderer);

        device.Start();
        Thread.Sleep(100);
        device.Stop();
        var first = renderer.Frames;
        device.Start();
        Thread.Sleep(100);
        device.Dispose(); // while running
        var second = renderer.Frames;
        device.Dispose();

        Assert.True(first > 0 && second > first);
        Thread.Sleep(100);
        Assert.Equal(second, renderer.Frames);
        Assert.Throws<ObjectDisposedException>(device.Start);
        Assert.Throws<ObjectDisposedException>(() => device.GetStats());
    }

    [Fact]
    public void The_renderers_format_reaches_the_callback_whatever_the_device_runs_at()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        var renderer = new SineRenderer(1);

        using var device = backend.Open(null, new AudioFormat(44100, 1), 256, renderer);
        device.Start();
        Thread.Sleep(200);
        device.Stop();

        Assert.True(renderer.Frames > 0); // mono frames of 44.1 kHz were asked for; the null device runs at its own rate
        Assert.Null(((MiniaudioOutputDevice)device).RenderFailure);
    }

    [Fact]
    public void A_renderer_that_throws_gets_silence_and_does_not_stop_the_device()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        var renderer = new SineRenderer(2) { Throw = new InvalidOperationException("broken") };

        using var device = (MiniaudioOutputDevice)backend.Open(null, Stereo, 512, renderer);
        device.Start();
        Thread.Sleep(200);
        device.Stop();

        Assert.Same(renderer.Throw, device.RenderFailure);
        Assert.True(device.GetStats().Callbacks > 1); // it kept calling
    }

    [Fact]
    public void An_explicit_id_from_the_list_opens_and_a_wrong_one_does_not()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        var id = backend.GetDevices()[0].Id;

        backend.Open(id, Stereo, 512, new SineRenderer(2)).Dispose();

        Assert.Throws<AudioBackendException>(() => backend.Open("WASAPI:0000", Stereo, 512, new SineRenderer(2)));
        Assert.Throws<AudioBackendException>(() => backend.Open("Null:zz", Stereo, 512, new SineRenderer(2)));
    }

    [Fact]
    public void Bad_arguments_are_refused_before_anything_native_happens()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        var renderer = new SineRenderer(2);

        Assert.Throws<ArgumentNullException>(() => backend.Open(null, Stereo, 512, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => backend.Open(null, new AudioFormat(0, 2), 512, renderer));
        Assert.Throws<ArgumentOutOfRangeException>(() => backend.Open(null, new AudioFormat(48000, 0), 512, renderer));
        Assert.Throws<ArgumentOutOfRangeException>(() => backend.Open(null, Stereo, 0, renderer));
        Assert.Throws<AudioBackendException>(() => backend.Open(null, new AudioFormat(48000, 100000), 512, renderer));
    }

    [Fact]
    public void The_audio_system_stays_alive_for_a_device_that_outlives_its_backend()
    {
        var backend = MiniaudioOutputBackend.CreateNull();
        var renderer = new SineRenderer(2);
        var device = backend.Open(null, Stereo, 512, renderer);

        backend.Dispose();
        device.Start();
        Thread.Sleep(100);
        device.Dispose();

        Assert.True(renderer.Frames > 0);
        Assert.Throws<ObjectDisposedException>(backend.GetDevices);
        Assert.Throws<ObjectDisposedException>(() => backend.Open(null, Stereo, 512, renderer));
    }

    [Fact]
    public void The_callback_path_allocates_nothing()
    {
        using var backend = MiniaudioOutputBackend.CreateNull();
        var renderer = new SineRenderer(2);
        using var device = backend.Open(null, Stereo, 512, renderer);

        device.Start();
        while (renderer.Calls < 300)
            Thread.Sleep(20);

        device.Stop();
        var allocations = renderer.AllocationsBetweenCalls();
        Assert.True(allocations.Length > 100);
        Assert.All(allocations.Skip(20), bytes => Assert.Equal(0, bytes));
    }

    [Fact]
    public void The_real_default_device_opens_and_plays_silence_when_asked_to()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HIBIKI_REAL_AUDIO") == "1", "Set HIBIKI_REAL_AUDIO=1 to open the real audio device (it plays silence).");

        using var backend = MiniaudioOutputBackend.Create();
        var devices = backend.GetDevices();
        Assert.NotEmpty(devices);
        Assert.Contains(devices, d => d.IsDefault);

        var renderer = new SilentRenderer();
        using var device = backend.Open(null, Stereo, 512, renderer);
        device.Start();
        Thread.Sleep(500);
        device.Stop();

        Assert.True(device.GetStats().Callbacks > 5);
        Assert.InRange(renderer.Frames, 12000, 36000);
    }

    private sealed class SilentRenderer : IAudioRenderer
    {
        private long _frames;
        public long Frames => Interlocked.Read(ref _frames);

        public void Render(Span<float> output)
        {
            output.Clear();
            Interlocked.Add(ref _frames, output.Length / 2);
        }
    }
}
