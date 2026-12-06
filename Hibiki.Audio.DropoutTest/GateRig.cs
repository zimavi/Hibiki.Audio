using Hibiki.Audio.Analysis;
using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Processors;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.DropoutTest;

/// <summary>
/// What the engine will later wire up, by hand: ring, pipeline with a few processors and a tap, safety stage, renderer
/// and a device, fed by a thread that plays a sine. The feeder stands in for the decoder.
/// </summary>
internal sealed class GateRig : IDisposable
{
    public static readonly AudioFormat Format = new(48000, 2);

    public const int BufferFrames = 512;
    private const int RingFrames = 24000; // 500 ms
    private const int PrefillFrames = 4800; // 100 ms
    private const int FeedFrames = 480;

    private readonly PcmRingBuffer _ring;
    private readonly AudioPipeline _pipeline = new(Format, BufferFrames);
    private readonly AudioTapBuffer _taps = new(Format, BufferFrames, 64);
    private readonly Thread _feeder;
    private readonly Thread _analysis;
    private volatile bool _stopping;
    private double _analysisLevel;

    public GateRig(IAudioOutputBackend backend, string? deviceId, float volume, SampleStorage storage = SampleStorage.Managed)
    {
        _ring = new PcmRingBuffer(Format.Channels, RingFrames, storage);
        _feeder = new Thread(Feed) { IsBackground = true, Name = "gate feeder" };
        _analysis = new Thread(Analyse) { IsBackground = true, Name = "gate analysis" };

        try
        {
            Device = Wire(backend, deviceId, volume);
        }
        catch
        {
            // The threads and what they use go in the order Dispose uses; there is no device yet.
            StopThreads();
            _pipeline.Dispose();
            _ring.Dispose();
            throw;
        }
    }

    private IAudioOutputDevice Wire(IAudioOutputBackend backend, string? deviceId, float volume)
    {
        var safety = new OutputSafetyStage(Format) { Volume = volume };
        Renderer = new AudioRenderer(_ring, _pipeline, safety, Format, BufferFrames, PrefillFrames);

        // A few processors of different kinds, as an app would have: a gain, a filter written as a callback, a
        // balance, and a tap that an analysis thread reads.
        _pipeline.Register(AudioPipelineStage.PreProcessing, new GainProcessor(0.9f));
        var lowPass = new float[Format.Channels];
        _pipeline.Register(AudioPipelineStage.Character, (Span<float> samples, in AudioProcessingContext context) =>
        {
            for (var i = 0; i < context.FrameCount; i++)
                for (var channel = 0; channel < context.Channels; channel++)
                {
                    ref var state = ref lowPass[channel];
                    state += 0.35f * (samples[i * context.Channels + channel] - state);
                    samples[i * context.Channels + channel] = state;
                }
        });
        _pipeline.Register(AudioPipelineStage.PostProcessing, new BalanceProcessor(0.1f));
        _pipeline.RegisterTap(AudioPipelineStage.PostProcessing, _taps.Write);

        Renderer.BeginGeneration(1);
        Renderer.PublishStart(1, 0, 0);
        Renderer.Playing = true;

        _feeder.Start();
        _analysis.Start();
        while (_ring.AvailableFrames < PrefillFrames)
            Thread.Sleep(1);

        return backend.Open(deviceId, Format, BufferFrames, Renderer);
    }

    public AudioRenderer Renderer { get; private set; } = null!;

    public IAudioOutputDevice Device { get; }

    public void Start() => Device.Start();

    public void Dispose()
    {
        // Device first (no callback runs after it), then the threads, and only then what they all use.
        Device.Dispose();
        StopThreads();
        _pipeline.Dispose();
        _ring.Dispose();
    }

    private void StopThreads()
    {
        _stopping = true;
        if (_feeder.IsAlive)
            _feeder.Join();

        if (_analysis.IsAlive)
            _analysis.Join();
    }

    private void Feed()
    {
        var block = new float[FeedFrames * Format.Channels];
        var phase = 0.0;
        while (!_stopping)
        {
            if (_ring.FreeFrames < FeedFrames)
            {
                Thread.Sleep(2);
                continue;
            }

            for (var i = 0; i < FeedFrames; i++)
            {
                var sample = (float)Math.Sin(phase) * 0.5f;
                phase += 2 * Math.PI * 440 / Format.SampleRate;
                block[i * 2] = sample;
                block[i * 2 + 1] = sample;
            }

            _ring.Write(block);
        }
    }

    private void Analyse()
    {
        var block = new float[_taps.MaximumSamples];
        while (!_stopping)
        {
            if (!_taps.TryRead(block, out var count, out _))
            {
                Thread.Sleep(1);
                continue;
            }

            var sum = 0.0;
            for (var i = 0; i < count; i++)
                sum += block[i] * block[i];

            _analysisLevel = Math.Sqrt(sum / Math.Max(1, count));
        }
    }

    /// <summary>Keeps the analysis result alive so the work is not optimised away.</summary>
    public double AnalysisLevel => _analysisLevel;
}
