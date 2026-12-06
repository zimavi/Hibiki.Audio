using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Processors;

/// <summary>Multiplies the samples. A change is spread over the next block so that it does not click.</summary>
public sealed class GainProcessor : IAudioProcessor
{
    private volatile float _target;
    private float _current;

    public GainProcessor(float gain = 1)
    {
        Gain = gain;
        _current = gain;
    }

    /// <summary>Linear factor, 1 leaving the audio unchanged. May be set from any thread.</summary>
    public float Gain
    {
        get => _target;
        set
        {
            if (!float.IsFinite(value) || value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Gain must be zero or more.");

            _target = value;
        }
    }

    public void Prepare(AudioFormat format, int maximumBlockSize) => Reset();

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        var target = _target;
        if (_current == 1 && target == 1)
            return;

        var step = (target - _current) / context.FrameCount;
        for (var frame = 0; frame < context.FrameCount; frame++)
        {
            var gain = frame == context.FrameCount - 1 ? target : _current + step * (frame + 1);
            foreach (ref var sample in samples.Slice(frame * context.Channels, context.Channels))
                sample *= gain;
        }

        _current = target;
    }

    /// <summary>After a discontinuity there is nothing to ramp from.</summary>
    public void Reset() => _current = _target;

    public void Dispose()
    {
    }
}
