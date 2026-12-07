using Hibiki.Audio.Processors;

namespace Hibiki.Audio.Tests;

public class ParametricEqualizerTests
{
    private const int Rate = 48000;
    private const int Block = 512;

    private static ParametricEqualizer Prepared(bool autoPreamp, params EqualizerBand[] bands)
    {
        var equalizer = new ParametricEqualizer { AutoPreamp = autoPreamp, Bands = bands };
        equalizer.Prepare(new AudioFormat(Rate, 2), Block);
        return equalizer;
    }

    // A second of a tone on the left and the same at half level on the right, processed in blocks.
    private static float[] Tone(ParametricEqualizer equalizer, double frequency, float level = 0.1f)
    {
        var samples = new float[Rate * 2];
        for (var i = 0; i < Rate; i++)
        {
            samples[i * 2] = level * (float)Math.Sin(2 * Math.PI * frequency * i / Rate);
            samples[i * 2 + 1] = samples[i * 2] / 2;
        }

        for (var offset = 0; offset < samples.Length; offset += Block * 2)
        {
            var block = samples.AsSpan(offset, Math.Min(Block * 2, samples.Length - offset));
            equalizer.Process(block, TestAudio.Context(block.Length / 2));
        }

        return samples;
    }

    // Level change in dB of one channel, once the filters have settled.
    private static double MeasuredDb(ParametricEqualizer equalizer, double frequency, int channel = 0)
    {
        var output = Tone(equalizer, frequency);
        var sum = 0.0;
        for (var i = Rate / 2; i < Rate; i++)
            sum += (double)output[i * 2 + channel] * output[i * 2 + channel];

        var expected = channel == 0 ? 0.1 : 0.05;
        return 20 * Math.Log10(Math.Sqrt(sum / (Rate / 2)) / (expected / Math.Sqrt(2)));
    }

    [Fact]
    public void Without_bands_every_bit_is_left_alone()
    {
        var equalizer = Prepared(autoPreamp: true);
        var samples = TestAudio.Sine(64);

        equalizer.Process(samples, TestAudio.Context(64));

        Assert.Equal(TestAudio.Sine(64), samples);
    }

    [Theory]
    [InlineData(EqualizerFilterType.Peak, 1000, 1000, 6)]
    [InlineData(EqualizerFilterType.Peak, 1000, 50, 0)]
    [InlineData(EqualizerFilterType.LowShelf, 1000, 50, 6)]
    [InlineData(EqualizerFilterType.LowShelf, 1000, 15000, 0)]
    [InlineData(EqualizerFilterType.HighShelf, 1000, 15000, 6)]
    [InlineData(EqualizerFilterType.HighShelf, 1000, 50, 0)]
    public void A_boosting_band_boosts_where_it_should_on_every_channel(EqualizerFilterType type, double corner, double tone, double expected)
    {
        var equalizer = Prepared(autoPreamp: false, new EqualizerBand(type, corner, GainDb: 6));

        Assert.Equal(expected, equalizer.GetResponseDb(tone, Rate), 0.1);
        Assert.Equal(expected, MeasuredDb(equalizer, tone), 0.1);
        Assert.Equal(expected, MeasuredDb(equalizer, tone, channel: 1), 0.1);
    }

    [Theory]
    [InlineData(EqualizerFilterType.LowPass, 12)]
    [InlineData(EqualizerFilterType.LowPass, 24)]
    [InlineData(EqualizerFilterType.LowPass, 36)]
    [InlineData(EqualizerFilterType.LowPass, 48)]
    [InlineData(EqualizerFilterType.HighPass, 12)]
    [InlineData(EqualizerFilterType.HighPass, 48)]
    public void A_pass_filter_falls_by_its_slope(EqualizerFilterType type, int slope)
    {
        var equalizer = Prepared(autoPreamp: false, new EqualizerBand(type, 1000, Slope: slope));
        var (oneOctave, twoOctaves) = type == EqualizerFilterType.LowPass ? (4000, 8000) : (250, 125);

        Assert.Equal(-3.01, equalizer.GetResponseDb(1000, Rate), 0.01);
        // The digital low-pass falls faster than the slope towards Nyquist, so the margin is wide.
        var fall = equalizer.GetResponseDb(oneOctave, Rate) - equalizer.GetResponseDb(twoOctaves, Rate);
        Assert.InRange(fall, slope * 0.95, slope * 1.2);
        Assert.Equal(-3.01, MeasuredDb(equalizer, 1000), 0.1);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(48)]
    public void On_a_pass_filter_Q_is_the_level_at_the_corner(int slope)
    {
        var equalizer = Prepared(autoPreamp: false, new EqualizerBand(EqualizerFilterType.LowPass, 1000, Q: 4, Slope: slope));

        Assert.Equal(20 * Math.Log10(4), equalizer.GetResponseDb(1000, Rate), 0.01);
    }

    [Fact]
    public void A_notch_removes_its_frequency()
    {
        var equalizer = Prepared(autoPreamp: false, new EqualizerBand(EqualizerFilterType.Notch, 1000, Q: 5));

        Assert.True(MeasuredDb(equalizer, 1000) < -60);
        Assert.Equal(0, MeasuredDb(equalizer, 100), 0.1);
    }

    [Fact]
    public void The_automatic_preamp_takes_off_the_peak_of_overlapping_bands()
    {
        var equalizer = Prepared(
            autoPreamp: true,
            new EqualizerBand(EqualizerFilterType.Peak, 900, GainDb: 6, Q: 2),
            new EqualizerBand(EqualizerFilterType.Peak, 1100, GainDb: 6, Q: 2));

        var highest = Enumerable.Range(500, 1000).Max(f => equalizer.GetResponseDb(f, Rate));

        Assert.True(highest > 7);
        Assert.Equal(-highest, equalizer.GetPreampDb(Rate), 0.01);
        Assert.Equal(0, MeasuredDb(equalizer, 1000) - (equalizer.GetResponseDb(1000, Rate) - highest), 0.05);
    }

    [Fact]
    public void The_automatic_preamp_finds_a_very_narrow_peak()
    {
        var equalizer = Prepared(autoPreamp: true, new EqualizerBand(EqualizerFilterType.Peak, 1234.5, GainDb: 12, Q: 100));

        Assert.Equal(-12, equalizer.GetPreampDb(Rate), 0.01);
    }

    [Fact]
    public void The_automatic_preamp_never_turns_up_and_the_manual_one_is_added()
    {
        var cut = Prepared(autoPreamp: true, new EqualizerBand(EqualizerFilterType.Peak, 1000, GainDb: -6));
        Assert.Equal(0, cut.GetPreampDb(Rate), 0.01);

        var boost = Prepared(autoPreamp: true, new EqualizerBand(EqualizerFilterType.Peak, 1000, GainDb: 6));
        boost.PreampDb = -2;
        Assert.Equal(-8, boost.GetPreampDb(Rate), 0.01);
        Assert.Equal(-2, MeasuredDb(boost, 1000), 0.1);

        boost.AutoPreamp = false;
        Assert.Equal(-2, boost.GetPreampDb(Rate), 0.01);
    }

    [Fact]
    public void A_change_while_playing_does_not_jump()
    {
        var equalizer = Prepared(autoPreamp: false);
        var before = Tone(equalizer, 100, 0.5f);

        equalizer.Bands = [new EqualizerBand(EqualizerFilterType.LowShelf, 500, GainDb: 12)];
        var after = Tone(equalizer, 100, 0.5f);

        // The loudest the new setting gets is 2.0; a 100 Hz tone of that level moves 0.027 a sample at most.
        float[] joined = [.. before[^(Block * 2)..], .. after[..(Block * 8)]];
        for (var i = 2; i < joined.Length; i += 2)
            Assert.True(Math.Abs(joined[i] - joined[i - 2]) < 0.04, $"Jump at {i}: {joined[i - 2]} to {joined[i]}");
    }

    [Fact]
    public void Removing_the_bands_returns_to_untouched_audio()
    {
        var equalizer = Prepared(autoPreamp: true, new EqualizerBand(EqualizerFilterType.Peak, 1000, GainDb: 6));
        Tone(equalizer, 1000);

        equalizer.Bands = [];
        Tone(equalizer, 1000);
        var samples = TestAudio.Sine(64);
        equalizer.Process(samples, TestAudio.Context(64));

        Assert.Equal(TestAudio.Sine(64), samples);
    }

    [Fact]
    public void A_reset_forgets_the_history()
    {
        var equalizer = Prepared(autoPreamp: false, new EqualizerBand(EqualizerFilterType.Peak, 100, GainDb: 12, Q: 10));
        Tone(equalizer, 100);

        equalizer.Reset();
        var silence = new float[Block * 2];
        equalizer.Process(silence, TestAudio.Context(Block));

        Assert.All(silence, x => Assert.Equal(0, x));
    }

    [Fact]
    public void A_bad_sample_does_not_stay_in_the_filters()
    {
        var equalizer = Prepared(autoPreamp: false, new EqualizerBand(EqualizerFilterType.Peak, 1000, GainDb: 6));
        var bad = new float[Block * 2];
        bad[0] = float.NaN;
        equalizer.Process(bad, TestAudio.Context(Block));

        Assert.Equal(6, MeasuredDb(equalizer, 1000), 0.1);
    }

    [Fact]
    public void Disabled_bands_and_bands_above_Nyquist_do_nothing()
    {
        var equalizer = Prepared(
            autoPreamp: true,
            new EqualizerBand(EqualizerFilterType.Peak, 1000, GainDb: 6, Enabled: false),
            new EqualizerBand(EqualizerFilterType.HighPass, 30000));
        var samples = TestAudio.Sine(64);

        equalizer.Process(samples, TestAudio.Context(64));

        Assert.Equal(TestAudio.Sine(64), samples);
    }

    [Fact]
    public void The_list_of_bands_is_copied_and_limited()
    {
        var bands = Enumerable.Repeat(new EqualizerBand(EqualizerFilterType.Peak, 1000), ParametricEqualizer.MaximumBands).ToList();
        var equalizer = new ParametricEqualizer { Bands = bands };

        bands.Add(bands[0]);

        Assert.Equal(ParametricEqualizer.MaximumBands, equalizer.Bands.Count);
        Assert.Throws<ArgumentException>(() => equalizer.Bands = bands);
    }

    [Theory]
    [InlineData(0, 0, 1, 12)]
    [InlineData(double.NaN, 0, 1, 12)]
    [InlineData(1000, 61, 1, 12)]
    [InlineData(1000, 0, 0, 12)]
    [InlineData(1000, 0, 1, 18)]
    public void Values_out_of_range_are_refused(double frequency, double gain, double q, int slope) =>
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ParametricEqualizer { Bands = [new EqualizerBand(EqualizerFilterType.Peak, frequency, gain, q, slope)] });
}
