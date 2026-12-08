using Hibiki.Audio.Stretch;

namespace Hibiki.Audio.IntegrationTests;

public class TimeStretcherTests
{
    private const int Rate = 48000;
    private const int Block = 512;

    private static float Tone(long frame, double frequency) => 0.5f * (float)Math.Sin(2 * Math.PI * frequency * frame / Rate);

    // Two seconds of output, fed the way the engine does: primed with the lead, then kept that far ahead. The right
    // channel carries another tone than the left.
    private static (float[] Left, float[] Right) Stretch(double speed, double pitch, int silentLead = 0)
    {
        using var stretcher = SignalsmithTimeStretcher.Create();
        stretcher.Configure(new AudioFormat(Rate, 2), Block, 2);
        long fed = 0;

        float[] Next(int frames)
        {
            var samples = new float[frames * 2];
            for (var i = 0; i < frames; i++, fed++)
            {
                if (fed < silentLead)
                    continue;

                samples[i * 2] = Tone(fed, 440);
                samples[i * 2 + 1] = Tone(fed, 1000);
            }

            return samples;
        }

        var lead = stretcher.GetLead(speed);
        stretcher.Prime(Next(lead), speed, pitch);

        var left = new List<float>();
        var right = new List<float>();
        var output = new float[Block * 2];
        for (var block = 1; left.Count < Rate * 2; block++)
        {
            var input = Next((int)(lead + (long)(block * Block * speed) - fed));
            stretcher.Process(input, output, pitch);
            for (var i = 0; i < Block; i++)
            {
                left.Add(output[i * 2]);
                right.Add(output[i * 2 + 1]);
            }
        }

        return ([.. left], [.. right]);
    }

    // Rising zero crossings over the second second.
    private static double Frequency(float[] samples) =>
        Enumerable.Range(Rate, Rate - 1).Count(i => samples[i] < 0 && samples[i + 1] >= 0);

    private static double Rms(ReadOnlySpan<float> samples)
    {
        var sum = 0.0;
        foreach (var sample in samples)
            sum += (double)sample * sample;

        return Math.Sqrt(sum / samples.Length);
    }

    [Theory]
    [InlineData(0.5, 1)]
    [InlineData(1.5, 1)]
    [InlineData(2, 1)]
    [InlineData(1, 2)]
    [InlineData(1, 0.5)]
    [InlineData(1.25, 1.25)]
    public void Pitch_goes_where_it_is_told_whatever_the_speed(double speed, double pitch)
    {
        var (left, right) = Stretch(speed, pitch);

        Assert.InRange(Frequency(left), 440 * pitch * 0.99, 440 * pitch * 1.01);
        Assert.InRange(Frequency(right), 1000 * pitch * 0.99, 1000 * pitch * 1.01);
        Assert.InRange(Rms(left.AsSpan(Rate)), 0.25, 0.45);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1)]
    [InlineData(2)]
    public void Output_starts_where_the_priming_input_did(double speed)
    {
        // A quarter of a second of silence, then the tones: the output must turn loud after silence/speed frames.
        var (left, _) = Stretch(speed, 1, silentLead: Rate / 4);

        var onset = Enumerable.Range(0, Rate).First(i => Math.Abs(left[i]) > 0.15f);

        Assert.InRange(onset, Rate / 4 / speed - Rate * 0.04, Rate / 4 / speed + Rate * 0.04);
    }

    [Fact]
    public async Task An_engine_with_it_supports_pitch()
    {
        await using var engine = new AudioEngineBuilder()
            .UseOutput(Miniaudio.MiniaudioOutputBackend.CreateNull())
            .UseStretch()
            .Build();

        Assert.True(engine.SupportsPitch);
    }

    // Two seconds of a tone as a source.
    private sealed class ToneSource(AudioFormat format) : Backends.IAudioDecoder
    {
        private long _frame;

        public Backends.AudioSourceInfo Info { get; } = new("tone", format.SampleRate, format.Channels);

        public long? Length => format.SampleRate * 2L;

        public bool CanSeek => true;

        public int Read(Span<float> destination)
        {
            var frames = (int)Math.Min(destination.Length / format.Channels, Length!.Value - _frame);
            for (var i = 0; i < frames; i++, _frame++)
                destination.Slice(i * format.Channels, format.Channels).Fill(Tone(_frame, 440));

            return frames;
        }

        public void Seek(long frame) => _frame = frame;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task A_source_plays_to_its_end_with_the_pitch_kept_and_shifted_on_the_way()
    {
        var token = TestContext.Current.CancellationToken;
        await using var engine = new AudioEngineBuilder()
            .UseOutput(Miniaudio.MiniaudioOutputBackend.CreateNull())
            .UseStretch()
            .Build();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Ended += (_, _) => ended.TrySetResult();
        engine.Error += (_, e) => ended.TrySetException(e.Exception);
        engine.Speed = 1.5;
        engine.KeepPitch = true;

        await engine.OpenAsync(AudioSource.FromDecoder(format => new ToneSource(format)), token);
        await engine.PlayAsync(token);
        await Task.Delay(300, token);
        engine.PitchShift = 4;
        await Task.Delay(200, token);
        engine.KeepPitch = false;
        engine.PitchShift = 0;

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

        Assert.Equal(TimeSpan.FromSeconds(2), engine.Position);
    }
}
