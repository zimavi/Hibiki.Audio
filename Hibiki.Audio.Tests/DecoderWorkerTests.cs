using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Decoding;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Tests;

public sealed class DecoderWorkerTests : IDisposable
{
    private const int Latency = 240; // the safety stage's delay at 48 kHz
    private const int Ramp = 240;
    private const int RingFrames = 24000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly PcmRingBuffer _ring = new(2, RingFrames);
    private readonly AudioRenderer _renderer;
    private readonly DecoderWorker _worker;
    private readonly List<(long Generation, Exception Exception)> _failures = [];
    private long _generation;

    public DecoderWorkerTests()
    {
        var format = TestAudio.Stereo;
        _renderer = new AudioRenderer(_ring, new AudioPipeline(format, 512), new OutputSafetyStage(format), format, 512, 4800);
        _worker = new DecoderWorker(_ring, _renderer, format, null, (generation, exception) =>
        {
            lock (_failures)
                _failures.Add((generation, exception));
        });
    }

    public void Dispose() => _worker.Dispose();

    private static AudioSource Tone(long? length, bool canSeek = true, Action<ToneDecoder>? created = null) =>
        AudioSource.FromDecoder(format =>
        {
            var decoder = new ToneDecoder(format, length, canSeek);
            created?.Invoke(decoder);
            return decoder;
        });

    private async Task<OpenedSource> Open(AudioSource source, long startFrame = 0)
    {
        var generation = ++_generation;
        _renderer.BeginGeneration(generation);
        return await _worker.OpenAsync(generation, source, startFrame).WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    private static void WaitFor(Func<bool> condition) =>
        Assert.True(SpinWait.SpinUntil(condition, Timeout), "Timed out waiting.");

    /// <summary>Plays the renderer 512 frames at a time and collects what comes out, until <paramref name="done"/>.</summary>
    private float[] Pump(Func<bool> done)
    {
        _renderer.Playing = true;
        var output = new List<float>();
        var block = new float[512 * 2];
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(stopwatch.Elapsed < Timeout, "Timed out pumping.");

            // Flat out the test would outrun the decoder; real devices are paced, so wait rather than underrun.
            if (!_worker.ReachedEnd && _ring.AvailableFrames < 1024)
            {
                Thread.Yield();
                continue;
            }

            _renderer.Render(block);
            output.AddRange(block);
            Thread.Yield();
        }

        return [.. output];
    }

    [Fact]
    public async Task A_source_is_decoded_into_the_ring_and_plays_out_exactly()
    {
        const int length = 20000; // fits in the ring, so nothing underruns while the test pumps flat out
        var opened = await Open(Tone(length));
        WaitFor(() => _worker.ReachedEnd);

        var output = Pump(() => _renderer.EndedGeneration == 1);

        Assert.Equal(("test-tone", (long?)length, true), (opened.Info.Codec, opened.Length, opened.CanSeek));
        Assert.Equal(length, _worker.DecodedFrame);
        Assert.Equal(0, _renderer.UnderrunEvents);
        for (var frame = Ramp; frame < length; frame++)
        {
            var expected = ToneDecoder.Sample(frame, 440, 48000);
            Assert.Equal(expected, output[(frame + Latency) * 2]);
            Assert.Equal(expected, output[(frame + Latency) * 2 + 1]);
        }
    }

    [Fact]
    public async Task A_start_frame_other_than_zero_seeks_first_and_the_position_follows()
    {
        await Open(Tone(20000), startFrame: 5000);
        WaitFor(() => _worker.ReachedEnd);

        Pump(() => _renderer.EndedGeneration == 1);

        Assert.Equal((1L, 20000L), _renderer.Position);
        Assert.Equal(15000, _ring.WritePosition);
    }

    [Fact]
    public async Task Decoding_waits_when_the_ring_is_full_and_goes_on_as_it_empties()
    {
        await Open(Tone(100000));
        WaitFor(() => _ring.FreeFrames < 2048);

        var held = _ring.WritePosition;
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(held, _ring.WritePosition);
        Assert.InRange(held, RingFrames - 2048, RingFrames);
        Assert.False(_worker.ReachedEnd);

        Pump(() => _ring.WritePosition > RingFrames + 3000);

        Assert.True(_worker.DecodedFrame > RingFrames + 3000);
    }

    [Fact]
    public async Task A_seek_starts_a_new_generation_at_the_frame_and_the_old_audio_is_dropped()
    {
        await Open(Tone(100000));
        WaitFor(() => _ring.FreeFrames < 2048);

        _renderer.BeginGeneration(2);
        await _worker.SeekAsync(2, 60000).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        var output = Pump(() => _renderer.Position.Generation == 2 && _renderer.Position.Frame >= 62000);

        Assert.Equal(2, _renderer.Position.Generation);
        Assert.True(_renderer.Position.Frame >= 62000);
        Assert.Empty(_failures);

        // After the fade-in, the last frames out are the tone from the new place, Latency frames behind the position.
        var frames = output.Length / 2;
        var source = _renderer.Position.Frame - Latency - 500;
        Assert.Equal(ToneDecoder.Sample(source, 440, 48000), output[(frames - 500) * 2], 5);
    }

    [Fact]
    public async Task A_seek_to_the_end_or_beyond_ends_the_generation()
    {
        await Open(Tone(30000));
        _renderer.BeginGeneration(2);

        await _worker.SeekAsync(2, 99999).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Pump(() => _renderer.EndedGeneration == 2);

        Assert.Empty(_failures);
    }

    [Fact]
    public async Task Seeking_a_source_that_cannot_seek_fails_without_a_new_generation()
    {
        await Open(Tone(null, canSeek: false));
        _renderer.BeginGeneration(2);

        await Assert.ThrowsAsync<NotSupportedException>(() => _worker.SeekAsync(2, 100).WaitAsync(Timeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_start_frame_on_a_source_that_cannot_seek_fails()
    {
        await Assert.ThrowsAsync<NotSupportedException>(() => Open(Tone(null, canSeek: false), startFrame: 10));
    }

    [Fact]
    public async Task Seeking_with_nothing_open_fails()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _worker.SeekAsync(1, 0).WaitAsync(Timeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_source_that_does_not_open_fails_the_request_and_the_worker_carries_on()
    {
        var broken = AudioSource.FromDecoder(_ => throw new IOException("not audio"));

        await Assert.ThrowsAsync<IOException>(() => Open(broken));
        await Open(Tone(20000));
        WaitFor(() => _worker.ReachedEnd);
    }

    [Fact]
    public async Task Opening_a_source_disposes_the_one_before_and_close_disposes_the_last()
    {
        var made = new List<ToneDecoder>();

        await Open(Tone(null, created: made.Add));
        await Open(Tone(null, created: made.Add));
        Assert.True(made[0].Disposed);
        Assert.False(made[1].Disposed);

        await _worker.CloseAsync().WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(made[1].Disposed);
    }

    [Fact]
    public async Task Disposing_the_worker_disposes_the_source()
    {
        var made = new List<ToneDecoder>();
        await Open(Tone(null, created: made.Add));

        _worker.Dispose();

        Assert.True(made[0].Disposed);
        Assert.Throws<ObjectDisposedException>(() => { _ = _worker.CloseAsync(); });
    }

    [Fact]
    public async Task A_decoder_that_throws_while_reading_is_reported_once_and_decoding_stops()
    {
        var source = AudioSource.FromDecoder(format => new ThrowingDecoder(format, afterFrames: 5000));
        await Open(source);

        WaitFor(() => { lock (_failures) return _failures.Count > 0; });
        await Task.Delay(50, TestContext.Current.CancellationToken);

        var failure = Assert.Single(_failures);
        Assert.Equal(1, failure.Generation);
        Assert.IsType<InvalidOperationException>(failure.Exception);
        Assert.Equal(5000, _ring.WritePosition);
        Assert.False(_worker.ReachedEnd);
    }

    [Fact]
    public async Task A_decoder_returning_more_than_asked_is_a_failure()
    {
        await Open(AudioSource.FromDecoder(format => new OverfullDecoder(format)));

        WaitFor(() => { lock (_failures) return _failures.Count > 0; });

        Assert.Contains("returned", _failures[0].Exception.Message);
        Assert.Equal(0, _ring.WritePosition);
    }

    [Fact]
    public async Task A_newer_request_replaces_one_not_yet_picked_up()
    {
        var release = new ManualResetEventSlim();
        var entered = new ManualResetEventSlim();
        var slow = AudioSource.FromDecoder(format =>
        {
            entered.Set();
            release.Wait(Timeout, TestContext.Current.CancellationToken);
            return new ToneDecoder(format);
        });

        var first = _worker.OpenAsync(1, slow, cancellationToken: TestContext.Current.CancellationToken);
        entered.Wait(Timeout, TestContext.Current.CancellationToken);
        var replaced = _worker.OpenAsync(2, Tone(1000), cancellationToken: TestContext.Current.CancellationToken);
        var latest = _worker.OpenAsync(3, Tone(2000), cancellationToken: TestContext.Current.CancellationToken);
        release.Set();

        await first.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<TaskCanceledException>(() => replaced.WaitAsync(Timeout, TestContext.Current.CancellationToken));
        Assert.Equal(2000, (await latest.WaitAsync(Timeout, TestContext.Current.CancellationToken)).Length);
    }

    private sealed class ThrowingDecoder(AudioFormat format, int afterFrames) : IAudioDecoder
    {
        private int _given;

        public AudioSourceInfo Info { get; } = new("throwing", format.SampleRate, format.Channels);

        public long? Length => null;

        public bool CanSeek => false;

        public int Read(Span<float> destination)
        {
            var frames = Math.Min(destination.Length / format.Channels, afterFrames - _given);
            if (frames <= 0)
                throw new InvalidOperationException("damaged");

            destination[..(frames * format.Channels)].Clear();
            _given += frames;
            return frames;
        }

        public void Seek(long frame) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class OverfullDecoder(AudioFormat format) : IAudioDecoder
    {
        public AudioSourceInfo Info { get; } = new("overfull", format.SampleRate, format.Channels);

        public long? Length => null;

        public bool CanSeek => false;

        public int Read(Span<float> destination) => destination.Length / format.Channels + 1;

        public void Seek(long frame) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
