using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Processors;

namespace Hibiki.Audio.Tests;

public class BuiltInProcessorTests
{
    private static float[] Process(IAudioProcessor processor, int frames = 4, int channels = 2, float value = 1)
    {
        var samples = TestAudio.Filled(frames * channels, value);
        processor.Process(samples, TestAudio.Context(frames, channels));
        return samples;
    }

    [Fact]
    public void Unity_gain_leaves_every_bit_alone()
    {
        var gain = new GainProcessor();
        var samples = TestAudio.Sine(64);

        gain.Process(samples, TestAudio.Context(64));

        Assert.Equal(TestAudio.Sine(64), samples);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_new_gain_is_reached_over_one_block_the_same_on_every_channel(int channels)
    {
        var gain = new GainProcessor();
        gain.Prepare(new AudioFormat(48000, channels), 512);
        gain.Gain = 0;

        var ramp = Process(gain, channels: channels);
        var after = Process(gain, channels: channels);

        Assert.Equal(new[] { 0.75f, 0.5f, 0.25f, 0f }.SelectMany(x => Enumerable.Repeat(x, channels)), ramp);
        Assert.All(after, x => Assert.Equal(0, x));
    }

    [Fact]
    public void A_reset_drops_the_ramp()
    {
        var gain = new GainProcessor();
        gain.Gain = 2;

        gain.Reset();

        Assert.All(Process(gain), x => Assert.Equal(2, x));
    }

    [Theory]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Gain_refuses_what_is_not_a_factor(float value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new GainProcessor().Gain = value);

    [Theory]
    [InlineData(0f, 1f, 1f)]
    [InlineData(0.25f, 0.75f, 1f)]
    [InlineData(1f, 0f, 1f)]
    [InlineData(-0.5f, 1f, 0.5f)]
    [InlineData(-1f, 1f, 0f)]
    public void Balance_turns_down_only_the_other_side(float balance, float left, float right)
    {
        var samples = Process(new BalanceProcessor(balance), frames: 2);

        Assert.Equal([left, right, left, right], samples);
    }

    [Fact]
    public void A_new_balance_is_reached_over_one_block()
    {
        var balance = new BalanceProcessor { Balance = 1 };

        Assert.Equal([0.5f, 1f, 0f, 1f], Process(balance, frames: 2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public void Balance_leaves_anything_but_stereo_alone(int channels) =>
        Assert.All(Process(new BalanceProcessor(1), channels: channels), x => Assert.Equal(1, x));

    [Theory]
    [InlineData(1.5f)]
    [InlineData(float.NaN)]
    public void Balance_refuses_values_out_of_range(float value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BalanceProcessor().Balance = value);
}
