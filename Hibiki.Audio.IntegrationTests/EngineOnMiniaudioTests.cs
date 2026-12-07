using Hibiki.Audio.Backends;
using Hibiki.Audio.Miniaudio;

namespace Hibiki.Audio.IntegrationTests;

public class EngineOnMiniaudioTests
{
    /// <summary>A quiet constant of a given length.</summary>
    private sealed class ShortDecoder(AudioFormat format, long length) : IAudioDecoder
    {
        private long _frame;

        public AudioSourceInfo Info { get; } = new("test", format.SampleRate, format.Channels);

        public long? Length => length;

        public bool CanSeek => true;

        public int Read(Span<float> destination)
        {
            var frames = (int)Math.Min(destination.Length / format.Channels, length - _frame);
            destination[..(frames * format.Channels)].Fill(0.1f);
            _frame += frames;
            return frames;
        }

        public void Seek(long frame) => _frame = Math.Min(frame, length);

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task The_engine_moves_between_native_devices_while_playing()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).Build();
        await engine.OpenAsync(AudioSource.FromDecoder(format => new ShortDecoder(format, 480000)), cancellation);
        await engine.PlayAsync(cancellation);
        var listed = engine.GetDevices()[0];
        Assert.True(engine.CurrentDevice!.IsDefault);

        await engine.SetDeviceAsync(listed.Id, cancellation);

        Assert.Equal(new AudioDeviceInfo(listed.Id, listed.Name, false), engine.CurrentDevice);
        await engine.SetDeviceAsync(null, cancellation);
        Assert.Equal(new AudioDeviceInfo("", listed.Name, true), engine.CurrentDevice);
        await Assert.ThrowsAsync<AudioBackendException>(() => engine.SetDeviceAsync("no such device", cancellation));

        var before = engine.RenderedPosition;
        await Task.Delay(300, cancellation);
        Assert.True(engine.RenderedPosition > before);
        Assert.Equal(AudioEngineState.Playing, engine.State);
    }

    [Fact]
    public async Task The_engine_plays_to_the_end_twice_through_the_native_null_device_and_reports_on_it()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).Build();
        var errors = new List<Exception>();
        var ended = new SemaphoreSlim(0);
        engine.Error += (_, e) => errors.Add(e.Exception);
        engine.StateChanged += (_, e) =>
        {
            if (e.Current == AudioEngineState.Ended)
                ended.Release();
        };

        await engine.OpenAsync(AudioSource.FromDecoder(format => new ShortDecoder(format, 14400)), cancellation); // 0.3 s
        await engine.PlayAsync(cancellation);
        Assert.True(await ended.WaitAsync(TimeSpan.FromSeconds(10), cancellation), "the first end");

        // The idle device is stopped by now or about to be; playing again has to start it again.
        await Task.Delay(100, cancellation);
        await engine.PlayAsync(cancellation);
        Assert.True(await ended.WaitAsync(TimeSpan.FromSeconds(10), cancellation), "the second end");

        var diagnostics = engine.GetDiagnostics();
        Assert.Equal(64, diagnostics.DeviceBuffer.TotalMilliseconds, 1.0);
        Assert.True(diagnostics.LongestCallback > TimeSpan.Zero);
        Assert.Equal(0, diagnostics.BypassedProcessors);
        Assert.Equal(TimeSpan.FromSeconds(0.3), engine.Position);
        Assert.Empty(errors);
    }
}
