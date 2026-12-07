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

    /// <summary>One block, with changes to the chain applied at once unless <paramref name="atOnce"/> is false.</summary>
    public static void Run(this AudioPipeline pipeline, float[] samples, int channels = 2, bool atOnce = true) =>
        pipeline.Process(samples, Context(samples.Length / channels, channels), atOnce);
}

/// <summary>Records what the pipeline does to a processor.</summary>
internal sealed class SpyProcessor : IAudioProcessor
{
    public int Prepared;
    public int Processed;
    public int Resets;
    public int Disposed;
    public bool UsedAfterDispose;

    public Action? OnPrepare { get; init; }
    public Action? OnProcess { get; init; }
    public Action? OnReset { get; init; }
    public Action? OnDispose { get; init; }

    public void Prepare(AudioFormat format, int maximumBlockSize)
    {
        Prepared++;
        OnPrepare?.Invoke();
    }

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        UsedAfterDispose |= Disposed > 0;
        Processed++;
        OnProcess?.Invoke();
        UsedAfterDispose |= Disposed > 0;
    }

    public void Reset()
    {
        Resets++;
        OnReset?.Invoke();
    }

    public void Dispose()
    {
        Disposed++;
        OnDispose?.Invoke();
    }
}
