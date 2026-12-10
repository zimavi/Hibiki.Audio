using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Tests;

internal static class TestAudio
{
    public static readonly AudioFormat Stereo = new(48000, 2);

    public static AudioProcessingContext Context(int frames, int channels = 2, long position = 0) =>
        new(48000, channels, frames, position, 1, AudioPipelineStage.Input, false);

    public static float[] Filled(int length, float value)
    {
        var samples = new float[length];
        Array.Fill(samples, value);
        return samples;
    }

    public static float[] Sine(int frames, int channels = 2, double frequency = 440)
    {
        var samples = new float[frames * channels];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (float)Math.Sin(2 * Math.PI * frequency * (i / channels) / 48000);

        return samples;
    }

    /// <summary>
    /// The runtime now and then allocates on a thread by itself (seen on macOS), so one clean pass out of a few is what
    /// counts: an allocation of the code's own comes back in every pass.
    /// </summary>
    /// <param name="prepare">Runs before each pass and is not measured.</param>
    public static void AssertAllocatesNothing(Action pass, Action? prepare = null)
    {
        var allocated = long.MaxValue;
        for (var attempt = 0; attempt < 5 && allocated != 0; attempt++)
        {
            prepare?.Invoke();
            var before = GC.GetAllocatedBytesForCurrentThread();
            pass();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, allocated);
    }

    /// <summary>One block, with changes to the chain applied at once unless <paramref name="atOnce"/> is false.</summary>
    public static void Run(this AudioPipeline pipeline, float[] samples, int channels = 2, bool atOnce = true) =>
        pipeline.Process(samples, Context(samples.Length / channels, channels), atOnce);
}

/// <summary>
/// Records what the pipeline does to a processor. The warm-up at registration (generation 0, then a reset) is kept
/// apart, so that the counts and hooks speak of audio only.
/// </summary>
internal sealed class SpyProcessor : IAudioProcessor
{
    public int Prepared;
    public int Processed;
    public int Resets;
    public int Disposed;
    public bool UsedAfterDispose;
    private bool _warming;

    public Action? OnPrepare { get; init; }
    public Action? OnProcess { get; init; }
    public Action? OnReset { get; init; }
    public Action? OnDispose { get; init; }
    public Action<float[], AudioProcessingContext>? OnWarmUp { get; init; }
    public Action? OnWarmUpReset { get; init; }

    public int Latency { get; init; }

    public int LatencyFrames => Latency;

    public void Prepare(AudioFormat format, int maximumBlockSize)
    {
        Prepared++;
        _warming = false;
        OnPrepare?.Invoke();
    }

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        if (context.StreamGeneration == 0)
        {
            OnWarmUp?.Invoke(samples.ToArray(), context);
            _warming = true;
            return;
        }

        UsedAfterDispose |= Disposed > 0;
        Processed++;
        OnProcess?.Invoke();
        UsedAfterDispose |= Disposed > 0;
    }

    public void Reset()
    {
        if (_warming)
        {
            _warming = false;
            OnWarmUpReset?.Invoke();
            return;
        }

        Resets++;
        OnReset?.Invoke();
    }

    public void Dispose()
    {
        Disposed++;
        OnDispose?.Invoke();
    }
}
