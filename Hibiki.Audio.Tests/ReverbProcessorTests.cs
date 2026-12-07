using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Processors;

namespace Hibiki.Audio.Tests;

public class ReverbProcessorTests
{
    private const int Rate = 48000;
    private const int Block = 512;

    private static ReverbProcessor Prepared(ReverbProcessor? reverb = null, int channels = 2, int rate = Rate)
    {
        reverb ??= new ReverbProcessor();
        reverb.Prepare(new AudioFormat(rate, channels), Block);
        return reverb;
    }

    private static float[] Run(ReverbProcessor reverb, float[] samples, int channels = 2)
    {
        for (var offset = 0; offset < samples.Length; offset += Block * channels)
        {
            var block = samples.AsSpan(offset, Math.Min(Block * channels, samples.Length - offset));
            reverb.Process(block, TestAudio.Context(block.Length / channels, channels));
        }

        return samples;
    }

    // A click on the left (and on every other channel), then silence.
    private static float[] Click(int frames = Rate * 2, int channels = 2)
    {
        var samples = new float[frames * channels];
        samples.AsSpan(0, channels).Fill(1);
        return samples;
    }

    private static double Energy(float[] samples, int fromFrame, int toFrame, int channels = 2) =>
        samples.Skip(fromFrame * channels).Take((toFrame - fromFrame) * channels).Sum(x => (double)x * x);

    [Fact]
    public void Without_wet_signal_every_bit_is_left_alone()
    {
        var reverb = Prepared(new ReverbProcessor { Wet = 0 });
        var samples = TestAudio.Sine(2048);

        Run(reverb, samples);

        Assert.Equal(TestAudio.Sine(2048), samples);
    }

    [Theory]
    [InlineData(44100, 1116)]
    [InlineData(48000, 1214)]
    [InlineData(96000, 2429)]
    public void The_first_echo_comes_after_the_same_time_at_any_rate(int rate, int expectedFrame)
    {
        var output = Run(Prepared(rate: rate), Click(rate));

        var first = Enumerable.Range(1, rate - 1).First(frame => output[frame * 2] != 0);

        Assert.Equal(expectedFrame, first);
    }

    [Fact]
    public void The_reverb_dies_away_and_a_larger_room_takes_longer()
    {
        var small = Run(Prepared(new ReverbProcessor { RoomSize = 0 }), Click());
        var large = Run(Prepared(new ReverbProcessor { RoomSize = 1 }), Click());

        Assert.True(Energy(small, Rate / 2, Rate) < Energy(small, 1, Rate / 2) / 100);
        Assert.True(Energy(large, Rate, Rate * 2) < Energy(large, 1, Rate));
        Assert.True(Energy(large, Rate / 2, Rate) > 100 * Energy(small, Rate / 2, Rate));
    }

    [Fact]
    public void Damping_takes_the_high_frequencies_first()
    {
        // The energy of the differences between neighbouring samples, against the energy: high for a bright tail.
        static double Brightness(float damping)
        {
            var output = Run(Prepared(new ReverbProcessor { Damping = damping }), Click());
            var left = output.Where((_, i) => i % 2 == 0).Skip(Rate / 4).Take(Rate / 2).ToArray();
            return left.Zip(left.Skip(1), (a, b) => (double)(b - a) * (b - a)).Sum() / left.Sum(x => (double)x * x);
        }

        Assert.True(Brightness(1) < Brightness(0) / 2);
    }

    [Theory]
    [InlineData(0f, true)]
    [InlineData(1f, false)]
    public void Width_sets_how_different_the_sides_are(float width, bool same)
    {
        var output = Run(Prepared(new ReverbProcessor { Width = width }), Click());

        Assert.Equal(same, Enumerable.Range(0, output.Length / 2).All(i => Math.Abs(output[i * 2] - output[i * 2 + 1]) < 1e-6));
    }

    [Fact]
    public void Mono_sounds_like_the_left_of_stereo_with_both_sides_the_same_way_in()
    {
        var stereo = Run(Prepared(new ReverbProcessor { Width = 1 }), Click());
        var mono = Run(Prepared(channels: 1), Click(channels: 1), channels: 1);

        Assert.Equal(stereo.Where((_, i) => i % 2 == 0), mono);
    }

    [Fact]
    public void Only_the_first_two_of_many_channels_are_touched()
    {
        var output = Run(Prepared(channels: 6), Click(channels: 6), channels: 6);

        Assert.True(Energy(output.Where((_, i) => i % 6 < 2).ToArray(), 1, Rate) > 0);
        Assert.All(output.Where((_, i) => i % 6 >= 2 && i >= 6), x => Assert.Equal(0, x));
        Assert.All(output.Take(6).Skip(2), x => Assert.Equal(1, x));
    }

    [Fact]
    public void A_reset_silences_the_room()
    {
        var reverb = Prepared();
        Run(reverb, Click(Block));

        reverb.Reset();

        Assert.All(Run(reverb, new float[Rate * 2]), x => Assert.Equal(0, x));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void A_bad_sample_does_not_stay_in_the_room(float bad)
    {
        var reverb = Prepared();
        var samples = new float[Block * 2];
        samples[0] = bad;
        Run(reverb, samples);

        Assert.All(Run(reverb, new float[Rate * 2]), x => Assert.Equal(0, x));
    }

    [Fact]
    public void A_new_level_is_reached_over_one_block()
    {
        var reverb = Prepared(new ReverbProcessor { Wet = 0 });
        reverb.Dry = 0;

        var samples = TestAudio.Filled(8, 1);
        reverb.Process(samples, TestAudio.Context(4));

        Assert.Equal([0.75f, 0.75f, 0.5f, 0.5f, 0.25f, 0.25f, 0f, 0f], samples);
    }

    [Theory]
    [InlineData(-0.1f)]
    [InlineData(1.1f)]
    [InlineData(float.NaN)]
    public void Values_out_of_range_are_refused(float value)
    {
        var reverb = new ReverbProcessor();

        Assert.Throws<ArgumentOutOfRangeException>(() => reverb.RoomSize = value);
        Assert.Throws<ArgumentOutOfRangeException>(() => reverb.Damping = value);
        Assert.Throws<ArgumentOutOfRangeException>(() => reverb.Wet = value);
        Assert.Throws<ArgumentOutOfRangeException>(() => reverb.Dry = value);
        Assert.Throws<ArgumentOutOfRangeException>(() => reverb.Width = value);
    }
}
