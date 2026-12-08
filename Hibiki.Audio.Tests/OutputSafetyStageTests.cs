using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Tests;

public class OutputSafetyStageTests
{
    private const int Latency = 240;
    private const int Ramp = 240; // 5 ms at 48 kHz

    private readonly OutputSafetyStage _stage = new(new AudioFormat(48000, 1));

    private float[] Run(float[] samples)
    {
        _stage.Process(samples);
        return samples;
    }

    /// <summary>Feeds a constant and returns what comes out once it has passed the delay.</summary>
    private float[] Steady(float value, int frames = 1000) => Run(TestAudio.Filled(frames + Latency, value))[Latency..];

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void What_is_not_a_number_becomes_silence_and_leaves_the_rest_alone(float bad)
    {
        var input = TestAudio.Filled(1000, 0.5f);
        input[100] = bad;

        var output = Run(input);

        Assert.Equal(0, output[100 + Latency]);
        Assert.All(output[Latency..].Where((_, i) => i != 100), x => Assert.Equal(0.5f, x));
    }

    [Fact]
    public void Neither_huge_samples_nor_a_huge_volume_produce_invalid_output()
    {
        _stage.Volume = float.MaxValue;
        _stage.Reset();
        var input = TestAudio.Filled(2000, float.MaxValue);
        input[3] = 0;
        input[4] = -float.Epsilon;
        input[5] = float.NaN;

        Assert.All(Run(input), x => Assert.InRange(x, -1, 1));

        _stage.Volume = 1;
        _stage.Reset();
        var huge = TestAudio.Filled(2000, 1e30f);
        huge[1000] = -1e38f;
        Assert.All(Run(huge), x => Assert.InRange(x, -1, 1));
    }

    [Fact]
    public void At_full_volume_audio_passes_bit_for_bit()
    {
        var input = TestAudio.Sine(2000, channels: 1);

        var output = Run((float[])input.Clone());

        Assert.Equal(input[..^Latency], output[Latency..]);
    }

    [Fact]
    public void A_volume_change_ramps_over_five_milliseconds()
    {
        Steady(0.5f);
        _stage.Volume = 0;

        var output = Run(TestAudio.Filled(1000, 0.5f));

        // The ramp is applied on the way in, so it comes out after the limiter's delay.
        var ramp = output[(Latency - 1)..(Latency + Ramp)];
        Assert.Equal(0.5f, ramp[0]);
        for (var i = 1; i < ramp.Length; i++)
            Assert.Equal(0.5f * (1 - (float)i / Ramp), ramp[i], 0.0001f);

        Assert.All(output[(Latency + Ramp - 1)..], x => Assert.Equal(0, x));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void The_ramp_does_not_depend_on_the_block_size(int block)
    {
        var other = new OutputSafetyStage(new AudioFormat(48000, 1));
        _stage.Volume = other.Volume = 0.25f;
        var whole = Run(TestAudio.Filled(1024, 0.8f));

        var pieces = TestAudio.Filled(1024, 0.8f);
        for (var offset = 0; offset < pieces.Length; offset += block)
            other.Process(pieces.AsSpan(offset, block));

        Assert.Equal(whole, pieces);
        Assert.Equal(0.2f, pieces[^1]);
    }

    [Fact]
    public void A_boost_is_limited_not_clipped_flat()
    {
        _stage.Volume = 4;
        _stage.Reset();
        var input = TestAudio.Sine(48000, channels: 1);

        var output = Run(input)[24000..];

        Assert.InRange(output.Max(), 0.99f, 1);
        // A clipped sine would sit at full scale most of the time; a limited one keeps its shape.
        Assert.True(output.Count(x => Math.Abs(x) > 0.999f) < output.Length / 10);
    }

    [Fact]
    public void A_reset_applies_the_volume_without_a_ramp()
    {
        _stage.Volume = 0.5f;

        _stage.Reset();

        Assert.All(Steady(0.5f), x => Assert.Equal(0.25f, x));
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Volume_refuses_what_is_not_a_factor(float value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => _stage.Volume = value);

    [Fact]
    public void Processing_allocates_nothing()
    {
        var stage = new OutputSafetyStage(TestAudio.Stereo);
        var block = TestAudio.Sine(512);

        // The warm-up takes the same paths as what is measured.
        Run();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Run()
        {
            for (var i = 0; i < 1000; i++)
            {
                block[0] = i % 7 == 0 ? 3 : float.NaN;
                stage.Volume = i % 2;
                stage.Process(block);
                if (i % 100 == 0)
                    stage.Reset();
            }
        }
    }
}
