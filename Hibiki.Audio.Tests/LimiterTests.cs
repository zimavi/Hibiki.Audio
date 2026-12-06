using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Tests;

public class LimiterTests
{
    private const int Latency = 240; // 5 ms at 48 kHz

    private static float[] Limit(float[] input, int channels = 2, int block = 512, int sampleRate = 48000)
    {
        var limiter = new Limiter(new AudioFormat(sampleRate, channels));
        var output = (float[])input.Clone();
        for (var offset = 0; offset < output.Length; offset += block * channels)
            limiter.Process(output.AsSpan(offset, Math.Min(block * channels, output.Length - offset)));

        return output;
    }

    private static float[] Noise(int length, float level, int seed = 1)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, length).Select(_ => (float)((random.NextDouble() * 2 - 1) * level))];
    }

    /// <summary>A mono signal that is quiet except for one frame.</summary>
    private static float[] Spike(int frames, int at, float peak, float rest = 0.5f)
    {
        var samples = TestAudio.Filled(frames, rest);
        samples[at] = peak;
        return samples;
    }

    [Theory]
    [InlineData(48000, 240)]
    [InlineData(44100, 220)]
    [InlineData(96000, 480)]
    public void The_delay_is_five_milliseconds(int sampleRate, int frames) =>
        Assert.Equal(frames, new Limiter(new AudioFormat(sampleRate, 2)).LatencyFrames);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Audio_up_to_full_scale_comes_out_bit_for_bit_only_later(int channels)
    {
        var input = Noise(4000 * channels, 1);
        input[10] = 1;
        input[11] = -1;

        var output = Limit(input, channels);

        Assert.All(output[..(Latency * channels)], x => Assert.Equal(0, x));
        Assert.Equal(input[..^(Latency * channels)], output[(Latency * channels)..]);
    }

    [Theory]
    [InlineData(1.001f)]
    [InlineData(4f)]
    [InlineData(1000f)]
    public void Nothing_gets_past_the_ceiling(float level)
    {
        var input = Noise(96000, level);
        Spike(100, 50, -level * 3).CopyTo(input, 5000);

        var output = Limit(input);

        Assert.True(output.Max(Math.Abs) <= 1.000001f, output.Max(Math.Abs).ToString());
    }

    [Fact]
    public void The_gain_slides_down_ahead_of_a_peak_and_reaches_it_in_time()
    {
        var output = Limit(Spike(2000, 1000, 4), channels: 1);
        var gain = output.Select((x, i) => i == 1000 + Latency ? x / 4 : x / 0.5f).ToArray();

        Assert.All(gain[Latency..1000], x => Assert.Equal(1, x)); // before the look-ahead sees the peak
        Assert.Equal(0.25f, gain[1000 + Latency], 5);
        for (var i = 1001; i <= 1000 + Latency; i++)
        {
            Assert.True(gain[i] < gain[i - 1], $"not falling at {i}");
            Assert.True(gain[i - 1] - gain[i] < 0.75f / Latency * 1.01f, $"a jump at {i}");
        }
    }

    [Fact]
    public void The_gain_recovers_with_a_100_ms_time_constant_and_then_is_exact_again()
    {
        const int peak = 1000;
        const int recovering = peak + 2 * Latency; // from here every gain in the average is a recovering one
        var output = Limit(Spike(96000, peak, 4), channels: 1);
        float Reduction(int frame) => 1 - output[frame] / 0.5f;

        // Over one time constant the remaining reduction falls to 1/e of what it was.
        Assert.Equal((float)Math.Exp(-1), Reduction(recovering + 4800) / Reduction(recovering), 0.002f);
        Assert.Equal((float)Math.Exp(-1), Reduction(recovering + 9600) / Reduction(recovering + 4800), 0.002f);
        Assert.All(output[(recovering + 72000)..], x => Assert.Equal(0.5f, x));
    }

    [Fact]
    public void All_channels_get_the_same_gain()
    {
        var input = TestAudio.Filled(4000, 0.5f);
        input[2000] = 5; // left of frame 1000 only

        var output = Limit(input);

        var right = output[(1000 + Latency) * 2 + 1];
        Assert.Equal(0.1f, right, 5);
        Assert.Equal(1, output[(1000 + Latency) * 2], 5);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(240)]
    [InlineData(241)]
    [InlineData(4096)]
    public void The_block_size_makes_no_difference(int block)
    {
        var input = Noise(20000, 2);

        Assert.Equal(Limit(input, block: 10000), Limit(input, block: block));
    }

    [Fact]
    public void A_reset_forgets_the_delayed_audio_and_the_reduction()
    {
        var limiter = new Limiter(TestAudio.Stereo);
        limiter.Process(Noise(4000, 8));

        limiter.Reset();
        var after = TestAudio.Filled(1000, 0.5f);
        limiter.Process(after);

        Assert.All(after[..(Latency * 2)], x => Assert.Equal(0, x));
        Assert.All(after[(Latency * 2)..], x => Assert.Equal(0.5f, x));
    }
}
