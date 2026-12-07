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

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            Block();

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        // Nor does a block with an entry fading in and another fading out.
        var leaving = pipeline.Register(AudioPipelineStage.Dynamics, new GainProcessor(0.5f));
        Block();
        leaving.Dispose();
        pipeline.Register(AudioPipelineStage.Spatial, static (Span<float> s, in AudioProcessingContext _) => s[0] += 0);
        equalizer.Bands = [new EqualizerBand(EqualizerFilterType.LowPass, 5000, Slope: 48)]; // and a filter moving

        before = GC.GetAllocatedBytesForCurrentThread();
        pipeline.Process(samples, in context);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Block()
        {
            pipeline.Process(samples, in context);
            pipeline.Reset();
            taps.TryRead(received, out _, out _);
        }
    }
}
