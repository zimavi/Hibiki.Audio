using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Tests;

public class PipelineLatencyTests
{
    private const AudioPipelineStage Stage = AudioPipelineStage.Character;
    private readonly AudioPipeline _pipeline = new(TestAudio.Stereo, 512);

    [Fact]
    public void The_latency_is_the_sum_of_what_the_registered_processors_delay_by()
    {
        Assert.Equal(0, _pipeline.LatencyFrames);

        var first = _pipeline.Register(Stage, new SpyProcessor { Latency = 100 });
        _pipeline.Register(AudioPipelineStage.Dynamics, new SpyProcessor { Latency = 20 });
        _pipeline.Register(Stage, new SpyProcessor());
        _pipeline.Register(Stage, (Span<float> _, in AudioProcessingContext _) => { });
        _pipeline.RegisterTap(Stage, (ReadOnlySpan<float> _, in AudioProcessingContext _) => { });

        Assert.Equal(120, _pipeline.LatencyFrames);

        first.Dispose();

        Assert.Equal(20, _pipeline.LatencyFrames);
    }

    [Fact]
    public void A_processor_that_threw_no_longer_counts_and_a_negative_latency_counts_as_none()
    {
        _pipeline.Register(Stage, new SpyProcessor { Latency = 100, OnProcess = () => throw new InvalidOperationException() });
        _pipeline.Register(Stage, new SpyProcessor { Latency = -50 });

        Assert.Equal(100, _pipeline.LatencyFrames);
        _pipeline.Run(new float[8]);

        Assert.Equal(0, _pipeline.LatencyFrames);
    }

    [Fact]
    public void Changes_made_in_one_update_count_together()
    {
        _pipeline.Update(() =>
        {
            _pipeline.Register(Stage, new SpyProcessor { Latency = 10 });
            _pipeline.Register(Stage, new SpyProcessor { Latency = 5 });
            Assert.Equal(0, _pipeline.LatencyFrames);
        });

        Assert.Equal(15, _pipeline.LatencyFrames);
    }
}
