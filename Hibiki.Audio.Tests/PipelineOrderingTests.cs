using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Tests;

public class PipelineOrderingTests
{
    private readonly AudioPipeline _pipeline = new(TestAudio.Stereo, 512);
    private readonly List<string> _calls = [];

    private AudioProcessingCallback Named(string name) => (Span<float> _, in AudioProcessingContext _) => _calls.Add(name);

    [Fact]
    public void Stages_run_in_ascending_order_whatever_the_registration_order()
    {
        foreach (var stage in Enum.GetValues<AudioPipelineStage>().Reverse())
            _pipeline.Register(stage, Named(stage.ToString()), AudioProcessingPriority.Normal);

        _pipeline.Run(new float[8]);

        Assert.Equal(Enum.GetValues<AudioPipelineStage>().Select(s => s.ToString()), _calls);
    }

    [Fact]
    public void A_stage_comes_before_any_priority()
    {
        _pipeline.Register(AudioPipelineStage.Character, Named("character first"), int.MinValue);
        _pipeline.Register(AudioPipelineStage.Input, Named("input last"), int.MaxValue);

        _pipeline.Run(new float[8]);

        Assert.Equal(["input last", "character first"], _calls);
    }

    [Fact]
    public void Priorities_order_a_stage_and_numbers_fit_between_the_named_ones()
    {
        const AudioPipelineStage stage = AudioPipelineStage.Dynamics;
        _pipeline.Register(stage, Named("last"), AudioProcessingPriority.Last);
        _pipeline.Register(stage, Named("50"), 50);
        _pipeline.Register(stage, Named("first"), AudioProcessingPriority.First);
        _pipeline.Register(stage, Named("low"), AudioProcessingPriority.Low);
        _pipeline.Register(stage, Named("normal"));

        _pipeline.Run(new float[8]);

        Assert.Equal(["first", "normal", "50", "low", "last"], _calls);
    }

    [Fact]
    public void Equal_priorities_keep_registration_order_across_callbacks_processors_and_taps()
    {
        var expected = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var name = i.ToString();
            expected.Add(name);
            switch (i % 3)
            {
                case 0:
                    _pipeline.Register(AudioPipelineStage.Spatial, Named(name));
                    break;
                case 1:
                    _pipeline.Register(AudioPipelineStage.Spatial, new SpyProcessor { OnProcess = () => _calls.Add(name) });
                    break;
                default:
                    _pipeline.RegisterTap(AudioPipelineStage.Spatial, (ReadOnlySpan<float> _, in AudioProcessingContext _) => _calls.Add(name));
                    break;
            }
        }

        _pipeline.Run(new float[8]);

        Assert.Equal(expected, _calls);
    }

    [Fact]
    public void Every_entry_is_told_its_own_stage()
    {
        var seen = new List<AudioPipelineStage>();
        _pipeline.Register(AudioPipelineStage.PostProcessing, (Span<float> _, in AudioProcessingContext c) => seen.Add(c.Stage));
        _pipeline.RegisterTap(AudioPipelineStage.PreProcessing, (ReadOnlySpan<float> _, in AudioProcessingContext c) => seen.Add(c.Stage));

        _pipeline.Run(new float[8]);

        Assert.Equal([AudioPipelineStage.PreProcessing, AudioPipelineStage.PostProcessing], seen);
    }

    [Fact]
    public void Entries_work_on_the_same_block_one_after_another()
    {
        var samples = TestAudio.Filled(8, 1);
        var tapped = 0f;
        _pipeline.Register(AudioPipelineStage.Input, (Span<float> s, in AudioProcessingContext _) => { foreach (ref var x in s) x += 1; });
        _pipeline.RegisterTap(AudioPipelineStage.Character, (ReadOnlySpan<float> s, in AudioProcessingContext _) => tapped = s[0]);
        _pipeline.Register(AudioPipelineStage.PostProcessing, (Span<float> s, in AudioProcessingContext _) => { foreach (ref var x in s) x *= 10; });

        _pipeline.Run(samples);

        Assert.Equal(2, tapped);
        Assert.All(samples, x => Assert.Equal(20, x));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 512)]
    [InlineData(2, 7)]
    [InlineData(2, 512)]
    public void Blocks_of_any_size_reach_the_entries_whole(int channels, int frames)
    {
        var pipeline = new AudioPipeline(new AudioFormat(48000, channels), 512);
        var length = 0;
        pipeline.Register(AudioPipelineStage.Input, (Span<float> s, in AudioProcessingContext c) => length = s.Length);

        pipeline.Run(new float[frames * channels], channels);

        Assert.Equal(frames * channels, length);
    }

    [Fact]
    public void An_unknown_stage_is_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => _pipeline.Register((AudioPipelineStage)150, Named("x")));
}
