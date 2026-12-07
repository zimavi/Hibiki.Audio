using BenchmarkDotNet.Attributes;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Processors;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Benchmarks;

// All stereo at 48 kHz. The time a block has: 64 frames 1.33 ms, 512 frames 10.7 ms, 2048 frames 42.7 ms.
internal static class Signal
{
    public static readonly AudioFormat Format = new(48000, 2);

    /// <summary>A 440 Hz tone at half of full scale, so that the limiter has nothing to do.</summary>
    public static float[] Tone(int frames)
    {
        var samples = new float[frames * Format.Channels];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = 0.5f * MathF.Sin(2 * MathF.PI * 440 * (i / Format.Channels) / Format.SampleRate);

        return samples;
    }

    public static void AddGains(AudioPipeline pipeline, int count)
    {
        for (var i = 0; i < count; i++)
            pipeline.Register(AudioPipelineStage.PreProcessing, new GainProcessor(0.99f));
    }
}

/// <summary>A block into the ring and out again.</summary>
[MemoryDiagnoser]
public class RingBenchmarks
{
    private PcmRingBuffer _ring = null!;
    private float[] _block = [];

    [Params(64, 512, 2048)]
    public int Frames { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _ring = new PcmRingBuffer(Signal.Format.Channels, 24000); // the engine's default, 500 ms
        _block = Signal.Tone(Frames);
    }

    [Benchmark]
    public int WriteAndRead()
    {
        _ring.Write(_block);
        return _ring.Read(_block);
    }
}

/// <summary>The DSP chain on its own, with the cheapest of processors: what the pipeline itself costs.</summary>
[MemoryDiagnoser]
public class PipelineBenchmarks
{
    private AudioPipeline _pipeline = null!;
    private AudioProcessingContext _context;
    private float[] _source = [];
    private float[] _block = [];

    [Params(64, 512, 2048)]
    public int Frames { get; set; }

    [Params(0, 1, 4, 16)]
    public int Processors { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _pipeline = new AudioPipeline(Signal.Format, Frames);
        Signal.AddGains(_pipeline, Processors);
        _context = new AudioProcessingContext(
            Signal.Format.SampleRate, Signal.Format.Channels, Frames, 0, 1, AudioPipelineStage.Input, false);
        _source = Signal.Tone(Frames);
        _block = new float[_source.Length];
    }

    [GlobalCleanup]
    public void Cleanup() => _pipeline.Dispose();

    // The copy keeps the gains from wearing the signal down to denormals; it is in every row alike.
    [Benchmark]
    public void Process()
    {
        _source.CopyTo(_block, 0);
        _pipeline.Process(_block, in _context);
    }
}

/// <summary>One device callback as the engine does it: ring, pipeline, volume and limiter.</summary>
[MemoryDiagnoser]
public class CallbackBenchmarks
{
    private PcmRingBuffer _ring = null!;
    private AudioPipeline _pipeline = null!;
    private AudioRenderer _renderer = null!;
    private float[] _source = [];
    private float[] _output = [];

    [Params(64, 512, 2048)]
    public int Frames { get; set; }

    [Params(0, 4)]
    public int Processors { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _ring = new PcmRingBuffer(Signal.Format.Channels, Frames * 4);
        _pipeline = new AudioPipeline(Signal.Format, Frames);
        Signal.AddGains(_pipeline, Processors);
        _renderer = new AudioRenderer(_ring, _pipeline, new OutputSafetyStage(Signal.Format), Signal.Format, Frames, 0);
        _renderer.BeginGeneration(1);
        _renderer.PublishStart(1, 0, 0);
        _renderer.Playing = true;
        _source = Signal.Tone(Frames);
        _output = new float[_source.Length];
    }

    [Benchmark]
    public void Render()
    {
        _ring.Write(_source); // the decoder's share, so that the ring does not run dry
        _renderer.Render(_output);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        // Silence is much cheaper than audio: make sure it was audio that got measured.
        var heard = _output.Any(sample => sample != 0);
        _pipeline.Dispose();
        if (!heard || _renderer.UnderrunEvents > 0 || _renderer.Failure is not null)
            throw new InvalidOperationException("The renderer was not playing.", _renderer.Failure);
    }
}
