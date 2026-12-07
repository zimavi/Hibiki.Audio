using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Tests;

public class PipelineFadeTests
{
    private const AudioPipelineStage Stage = AudioPipelineStage.Character;
    private const int Fade = 240; // 5 ms at 48 kHz
    private readonly AudioPipeline _pipeline = new(TestAudio.Stereo, 512);

    /// <summary>One block of ones, as playing audio: changes are faded. Returns the left channel.</summary>
    private float[] Play(int frames)
    {
        var samples = new float[frames * 2];
        Array.Fill(samples, 1f);
        _pipeline.Run(samples, atOnce: false);

        Assert.All(Enumerable.Range(0, frames), i => Assert.Equal(samples[i * 2], samples[i * 2 + 1]));
        return [.. Enumerable.Range(0, frames).Select(i => samples[i * 2])];
    }

    private static void Silence(Span<float> samples, in AudioProcessingContext context) => samples.Clear();

    [Fact]
    public void An_added_entry_fades_in_and_a_removed_one_fades_out_over_5_ms()
    {
        var registration = _pipeline.Register(Stage, Silence);

        var coming = Play(512);
        Assert.Equal(1 - 1f / Fade, coming[0], 5);
        Assert.Equal(0.5f, coming[Fade / 2 - 1], 5);
        Assert.Equal(0f, coming[Fade - 1], 5);
        Assert.All(coming[Fade..], x => Assert.Equal(0f, x));

        registration.Dispose();
        var going = Play(512);
        Assert.Equal(1f / Fade, going[0], 5);
        Assert.Equal(0.5f, going[Fade / 2 - 1], 5);
        Assert.All(going[Fade..], x => Assert.Equal(1f, x));

        Assert.All(Play(512), x => Assert.Equal(1f, x));
    }

    [Fact]
    public void A_removed_processor_runs_until_its_fade_ends_and_only_then_is_disposed()
    {
        var processor = new SpyProcessor();
        var registration = _pipeline.Register(Stage, processor);
        _pipeline.Run(new float[8]);

        registration.Dispose();
        Play(Fade - 1);
        _pipeline.Collect();
        Assert.Equal((2, 0), (processor.Processed, processor.Disposed));

        Play(1);
        _pipeline.Collect();
        Assert.Equal((3, 1), (processor.Processed, processor.Disposed));

        Play(8);
        Assert.Equal(3, processor.Processed);
    }

    [Fact]
    public void An_entry_removed_halfway_in_fades_out_from_where_it_was()
    {
        var registration = _pipeline.Register(Stage, Silence);
        Play(Fade / 4);

        registration.Dispose();
        var going = Play(Fade);

        Assert.Equal(0.75f + 1f / Fade, going[0], 5);
        Assert.All(going[(Fade / 4)..], x => Assert.Equal(1f, x));
    }

    [Fact]
    public void Nothing_fades_when_nothing_was_audible_before_the_block()
    {
        var removed = new SpyProcessor();
        var registration = _pipeline.Register(AudioPipelineStage.Input, removed);
        _pipeline.Run(new float[8]);
        registration.Dispose();
        _pipeline.Register(Stage, Silence);

        var samples = new float[] { 1, 1, 1, 1 };
        _pipeline.Run(samples);

        Assert.Equal([0f, 0f, 0f, 0f], samples);
        Assert.Equal(1, removed.Processed);
    }

    [Fact]
    public void A_processor_disposed_while_nothing_renders_is_not_called_again_even_mid_fade()
    {
        var processor = new SpyProcessor();
        var registration = _pipeline.Register(Stage, processor);
        _pipeline.Run(new float[8]);
        registration.Dispose();
        Play(8);

        _pipeline.Collect(quiescent: true);
        Play(8);

        Assert.Equal((2, 1, false), (processor.Processed, processor.Disposed, processor.UsedAfterDispose));
    }

    [Fact]
    public void A_tap_is_there_at_once_and_gone_at_once()
    {
        var calls = 0;
        var tap = _pipeline.RegisterTap(Stage, (ReadOnlySpan<float> _, in AudioProcessingContext _) => calls++);
        Play(8);

        tap.Dispose();
        Play(8);

        Assert.Equal(1, calls);
    }
}
