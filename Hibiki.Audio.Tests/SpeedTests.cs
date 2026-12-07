using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Tests;

public class SpeedTests
{
    private const int Rate = 48000;
    private const int Block = 512;

    private readonly PcmRingBuffer _ring = new(1, Rate * 4);
    private readonly SpeedResampler _resampler;

    public SpeedTests() => _resampler = new SpeedResampler(_ring, 1, Block);

    private static float[] Tone(double frequency, int frames) =>
        [.. Enumerable.Range(0, frames).Select(i => 0.5f * (float)Math.Sin(2 * Math.PI * frequency * i / Rate))];

    // Everything the resampler gives for what is in the ring, and the source frames that took.
    private (float[] Output, double Advanced) Drain(double speed, long? end)
    {
        var output = new List<float>();
        var total = 0.0;
        var block = new float[Block];
        while (true)
        {
            var (frames, advanced) = _resampler.Read(block, speed, end);
            output.AddRange(block.AsSpan(0, frames));
            total += advanced;
            if (frames < Block)
                return ([.. output], total);
        }
    }

    private static double Frequency(ReadOnlySpan<float> samples)
    {
        var rising = new List<double>();
        for (var i = 1; i < samples.Length; i++)
        {
            if (samples[i - 1] < 0 && samples[i] >= 0)
                rising.Add(i - 1 + samples[i - 1] / (samples[i - 1] - samples[i]));
        }

        return Rate * (rising.Count - 1) / (rising[^1] - rising[0]);
    }

    private static double Rms(ReadOnlySpan<float> samples)
    {
        var sum = 0.0;
        foreach (var sample in samples)
            sum += (double)sample * sample;

        return Math.Sqrt(sum / samples.Length);
    }

    [Fact]
    public void At_speed_1_every_bit_passes()
    {
        var tone = Tone(1000, 5000);
        _ring.Write(tone);

        var (output, advanced) = Drain(1, end: 5000);

        Assert.Equal(tone, output);
        Assert.Equal(5000, advanced);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.8)]
    [InlineData(1.25)]
    [InlineData(2)]
    public void Speed_changes_length_and_pitch_together_and_keeps_the_level(double speed)
    {
        _ring.Write(Tone(1000, Rate));

        var (output, advanced) = Drain(speed, end: Rate);

        Assert.Equal(Rate / speed, output.Length, 2.0);
        Assert.Equal(Rate, advanced, 2.0);
        var middle = output.AsSpan(1000, output.Length - 2000);
        Assert.Equal(1000 * speed, Frequency(middle), 0.1);
        Assert.Equal(0.5 / Math.Sqrt(2), Rms(middle), 0.001);
    }

    [Fact]
    public void What_would_fold_back_is_filtered_out_when_speeding_up()
    {
        _ring.Write(Tone(15000, Rate)); // at twice the speed that is 30 kHz, above Nyquist

        var (output, _) = Drain(2, end: Rate);

        Assert.True(Rms(output.AsSpan(1000, output.Length - 2000)) < 0.0005);
    }

    [Fact]
    public void Running_dry_loses_nothing()
    {
        var tone = Tone(1000, Rate);
        _ring.Write(tone.AsSpan(0, 3000));
        var (first, firstAdvanced) = Drain(1.5, end: null);

        _ring.Write(tone.AsSpan(3000));
        var (rest, restAdvanced) = Drain(1.5, end: Rate);

        float[] joined = [.. first, .. rest];
        Assert.Equal(Rate / 1.5, joined.Length, 2.0);
        Assert.Equal(Rate, firstAdvanced + restAdvanced, 2.0);
        Assert.Equal(1500, Frequency(joined.AsSpan(100, joined.Length - 200)), 0.1);
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(0.5)]
    public void Changing_speed_and_back_does_not_click(double speed)
    {
        _ring.Write(Tone(200, Rate));
        var output = new List<float>();
        var block = new float[Block];
        foreach (var next in new[] { 1, 1, speed, speed, 1, 1 })
        {
            Assert.Equal(Block, _resampler.Read(block, next, null).Frames);
            output.AddRange(block);
        }

        // The steepest a 200 Hz tone gets at double speed.
        var limit = 0.5 * 2 * Math.PI * 400 / Rate * 1.01;
        Assert.All(output.Zip(output.Skip(1)), pair => Assert.True(Math.Abs(pair.Second - pair.First) <= limit));
    }

    [Fact]
    public void Reading_allocates_nothing()
    {
        _ring.Write(Tone(1000, Rate));
        var block = new float[Block];
        _resampler.Read(block, 1.3, null);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 40; i++)
            _resampler.Read(block, i % 2 == 0 ? 1.7 : 0.6, null);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void The_renderer_follows_the_source_at_the_chosen_speed()
    {
        var format = new AudioFormat(Rate, 1);
        var renderer = new AudioRenderer(_ring, new AudioPipeline(format, Block), new OutputSafetyStage(format), format, Block, 200);
        renderer.Speed = 2;
        renderer.BeginGeneration(1);
        renderer.PublishStart(1, 0, 100);
        _ring.Write(Tone(1000, 20000));
        renderer.Playing = true;
        var block = new float[Block];

        for (var i = 0; i < 10; i++)
            renderer.Render(block);

        Assert.Equal(100 + 10 * Block * 2, renderer.Position.Frame, 2.0);

        // To the end: 20,000 source frames last 10,000 frames, then the safety stage's delay.
        renderer.PublishEnd(1, 20000);
        var calls = 10;
        while (renderer.EndedGeneration != 1 && calls < 100)
        {
            renderer.Render(block);
            calls++;
        }

        Assert.Equal((10000 + 240 + Block - 1) / Block, calls);
        Assert.Equal(100 + 20000, renderer.Position.Frame, 2.0);
        Assert.Equal(0, renderer.UnderrunEvents);
    }
}
