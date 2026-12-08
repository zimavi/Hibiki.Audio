using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Tests;

public class TimeStretchTests
{
    private const int Rate = 48000;
    private const int Block = 512;
    private const int Frames = 60000;

    // Stands in for a real stretcher: gives back the input it was fed, skipping or repeating frames to fill the output,
    // and so is exactly as far behind its input as it was primed. It ignores the pitch but remembers it.
    private sealed class FakeStretcher : ITimeStretcher
    {
        private readonly float[] _fed = new float[Frames * 3];
        private int _count;
        private int _at;

        public int Primes { get; private set; }

        public int Calls { get; private set; }

        public double Pitch { get; private set; }

        public bool Disposed { get; private set; }

        public AudioFormat? Configured { get; private set; }

        public void Configure(AudioFormat format, int maximumBlockSize, double maximumSpeed) => Configured = format;

        public int GetLead(double speed) => 1000 + (int)(1000 * speed);

        public void Prime(ReadOnlySpan<float> input, double speed, double pitch)
        {
            input.CopyTo(_fed);
            _count = input.Length;
            _at = 0;
            Pitch = pitch;
            Primes++;
        }

        public void Process(ReadOnlySpan<float> input, Span<float> output, double pitch)
        {
            input.CopyTo(_fed.AsSpan(_count));
            _count += input.Length;
            for (var i = 0; i < output.Length; i++)
                output[i] = _fed[_at + (int)((long)i * input.Length / output.Length)];

            _at += input.Length;
            Pitch = pitch;
            Calls++;
        }

        public void Dispose() => Disposed = true;
    }

    private readonly PcmRingBuffer _ring = new(1, Frames);
    private readonly FakeStretcher _stretcher = new();
    private readonly SpeedStage _stage;
    private readonly float[] _block = new float[Block];

    public TimeStretchTests() => _stage = new SpeedStage(_ring, 1, Block, _stretcher);

    // Every sample says which source frame it is.
    private static float[] Counting(int from, int count) => [.. Enumerable.Range(from, count).Select(i => (float)i)];

    private (List<float> Output, double Advanced) Read(int blocks, double speed, bool stretch, long? end = null)
    {
        var output = new List<float>();
        var advanced = 0.0;
        for (var i = 0; i < blocks; i++)
        {
            var (frames, moved) = _stage.Read(_block, speed, end, stretch, pitch: 1);
            output.AddRange(_block.AsSpan(0, frames));
            advanced += moved;
        }

        return (output, advanced);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_stream_starts_stretched_at_its_first_frame(double speed)
    {
        _ring.Write(Counting(0, Frames));

        var (output, advanced) = Read(10, speed, stretch: true);

        Assert.Equal(1, _stretcher.Primes);
        Assert.Equal(10 * Block, output.Count);
        Assert.Equal(10 * Block * speed, advanced, 1.0);
        Assert.All(Enumerable.Range(0, output.Count), i => Assert.Equal(i * speed, output[i], 1.5));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    public void Switching_the_stretcher_on_and_off_does_not_move_in_the_source(double speed)
    {
        _ring.Write(Counting(0, Frames));

        var output = new List<float>();
        foreach (var stretch in new[] { false, true, false, true })
            output.AddRange(Read(4, speed, stretch).Output);

        Assert.Equal(16 * Block, output.Count);
        Assert.Equal(2, _stretcher.Primes);
        Assert.All(Enumerable.Range(100, output.Count - 100), i => Assert.Equal(i * speed, output[i], 2.0));
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1)]
    [InlineData(2)]
    public void The_stream_ends_where_the_source_does(double speed)
    {
        _ring.Write(Counting(0, 10000));

        var (output, advanced) = Read(50, speed, stretch: true, end: 10000);

        Assert.Equal(10000 / speed, output.Count, 1.0);
        Assert.Equal(10000, advanced, 2.0);
    }

    [Fact]
    public void A_stream_shorter_than_the_lead_is_still_played()
    {
        _ring.Write(Counting(0, 300));

        var (output, _) = Read(3, 1, stretch: true, end: 300);

        Assert.Equal(Counting(0, 300), output);
    }

    [Fact]
    public void Running_dry_loses_nothing()
    {
        _ring.Write(Counting(0, 5000));
        var output = Read(20, 1.5, stretch: true).Output;

        _ring.Write(Counting(5000, 5000));
        output.AddRange(Read(20, 1.5, stretch: true, end: 10000).Output);

        Assert.Equal(10000 / 1.5, output.Count, 2.0);
        Assert.All(Enumerable.Range(0, output.Count), i => Assert.Equal(i * 1.5, output[i], 2.0));
    }

    [Fact]
    public void A_lead_longer_than_the_ring_is_gathered_over_several_reads()
    {
        var ring = new PcmRingBuffer(1, 1024);
        var stage = new SpeedStage(ring, 1, Block, _stretcher);
        var written = 0;
        for (var i = 0; i < 20; i++)
        {
            var count = ring.FreeFrames;
            ring.Write(Counting(written, count));
            written += count;
            stage.Read(_block, 1, null, stretch: true);
        }

        Assert.Equal(1, _stretcher.Primes);
        Assert.True(_stretcher.Calls > 5);
    }

    [Fact]
    public void Stretching_allocates_nothing()
    {
        _ring.Write(Counting(0, Frames));

        // The warm-up takes the same paths as what is measured: both speeds, starting and stopping the stretcher.
        void Read(int i) => _stage.Read(_block, i % 2 == 0 ? 1.7 : 0.6, null, stretch: i % 5 != 0);
        for (var i = 0; i < 40; i++)
            Read(i);

        var allocated = new long[40];
        for (var i = 0; i < allocated.Length; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            Read(i);
            allocated[i] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.True(
            allocated.All(bytes => bytes == 0),
            "Allocated at: " + string.Join(", ", allocated.Select((bytes, i) => (bytes, i)).Where(x => x.bytes != 0)));
    }

    [Theory]
    [InlineData(1, false, 0, null)] // nothing to do
    [InlineData(1.5, false, 0, null)] // the resampler's job
    [InlineData(1, true, 0, null)] // nothing to keep
    [InlineData(1.5, true, 0, 1.0)]
    [InlineData(1, false, 12, 2.0)]
    [InlineData(1.5, false, -12, 0.75)] // on top of what the speed does
    [InlineData(1.5, true, 12, 2.0)]
    public void The_renderer_asks_for_the_stretcher_only_when_the_pitch_needs_it(
        double speed, bool keepPitch, double shift, double? expectedPitch)
    {
        var format = new AudioFormat(Rate, 1);
        var renderer = new AudioRenderer(
            _ring, new AudioPipeline(format, Block), new OutputSafetyStage(format), format, Block, 200, _stretcher)
        {
            Speed = speed,
            KeepPitch = keepPitch,
            PitchShift = shift,
            Playing = true,
        };
        renderer.BeginGeneration(1);
        renderer.PublishStart(1, 0, 0);
        _ring.Write(Counting(0, Frames));

        for (var i = 0; i < 4; i++)
            renderer.Render(_block);

        Assert.Equal(expectedPitch is null ? 0 : 1, _stretcher.Primes);
        if (expectedPitch is { } pitch)
            Assert.Equal(pitch, _stretcher.Pitch, 0.001);

        Assert.Equal(4 * Block * speed, renderer.Position.Frame, 2.0);
    }

    [Fact]
    public async Task Without_a_stretcher_the_pitch_controls_refuse()
    {
        await using var engine = new AudioEngineBuilder().UseOutput(new VirtualOutputBackend()).Build();

        Assert.False(engine.SupportsPitch);
        Assert.Throws<NotSupportedException>(() => engine.KeepPitch = true);
        Assert.Throws<NotSupportedException>(() => engine.PitchShift = 1);
        engine.KeepPitch = false; // resetting to the default is fine
        engine.PitchShift = 0;
    }

    [Fact]
    public async Task The_engine_configures_and_disposes_its_stretcher()
    {
        var engine = new AudioEngineBuilder().UseOutput(new VirtualOutputBackend()).UseTimeStretcher(_stretcher).Build();

        Assert.True(engine.SupportsPitch);
        Assert.Equal(new AudioFormat(48000, 2), _stretcher.Configured);
        engine.KeepPitch = true;
        engine.PitchShift = -12;
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.PitchShift = 12.5);
        Assert.Equal((true, -12.0), (engine.KeepPitch, engine.PitchShift));

        await engine.DisposeAsync();

        Assert.True(_stretcher.Disposed);
    }
}
