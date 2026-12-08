using Hibiki.Audio.Analysis;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Processors;

namespace Hibiki.Audio.Tests;

public class AllocationTests
{
    [Fact]
    public void Rendering_a_steady_chain_allocates_nothing()
    {
        var pipeline = new AudioPipeline(TestAudio.Stereo, 512);
        var taps = new AudioTapBuffer(TestAudio.Stereo, 512, 4);
        pipeline.Register(AudioPipelineStage.PreProcessing, new GainProcessor(0.5f));
        pipeline.Register(AudioPipelineStage.PostProcessing, new BalanceProcessor(0.25f));
        pipeline.Register(AudioPipelineStage.Character, static (Span<float> s, in AudioProcessingContext _) => s[0] += 0);
        var equalizer = new ParametricEqualizer { Bands = [new EqualizerBand(EqualizerFilterType.Peak, 1000, GainDb: 3)] };
        pipeline.Register(AudioPipelineStage.Character, equalizer);
        pipeline.Register(AudioPipelineStage.Spatial, new ReverbProcessor());
        pipeline.RegisterTap(AudioPipelineStage.PostProcessing, taps.Write);
        var samples = TestAudio.Sine(512);
        var received = new float[taps.MaximumSamples];
        var context = TestAudio.Context(512);
        for (var i = 0; i < 100; i++)
            Block();

        TestAudio.AssertAllocatesNothing(() =>
        {
            for (var i = 0; i < 1000; i++)
                Block();
        });

        // Nor does a block with an entry fading in and another fading out.
        var frequency = 5000;
        TestAudio.AssertAllocatesNothing(
            () => pipeline.Process(samples, in context),
            prepare: () =>
            {
                var leaving = pipeline.Register(AudioPipelineStage.Dynamics, new GainProcessor(0.5f));
                Block();
                leaving.Dispose();
                pipeline.Register(AudioPipelineStage.Spatial, static (Span<float> s, in AudioProcessingContext _) => s[0] += 0);
                frequency += 100; // and a filter moving
                equalizer.Bands = [new EqualizerBand(EqualizerFilterType.LowPass, frequency, Slope: 48)];
            });

        void Block()
        {
            pipeline.Process(samples, in context);
            pipeline.Reset();
            taps.TryRead(received, out _, out _);
        }
    }
}
