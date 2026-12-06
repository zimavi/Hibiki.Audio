using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Processors;

/// <summary>
/// Stereo balance: moving to one side turns the other channel down linearly, and the centre leaves the audio
/// unchanged. Anything but stereo passes through. A change is spread over the next block so that it does not click.
/// </summary>
public sealed class BalanceProcessor : IAudioProcessor
{
    private volatile float _target;
    private float _current;

    public BalanceProcessor(float balance = 0)
    {
        Balance = balance;
        _current = balance;
    }

    /// <summary>-1 is left only, 0 the centre, 1 right only. May be set from any thread.</summary>
    public float Balance
    {
        get => _target;
        set
        {
            if (!(value >= -1 && value <= 1))
                throw new ArgumentOutOfRangeException(nameof(value), value, "Balance must be between -1 and 1.");

            _target = value;
        }
    }

    public void Prepare(AudioFormat format, int maximumBlockSize) => Reset();

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        var target = _target;
        if (context.Channels != 2 || (_current == 0 && target == 0))
            return;

        var step = (target - _current) / context.FrameCount;
        for (var frame = 0; frame < context.FrameCount; frame++)
        {
            var balance = frame == context.FrameCount - 1 ? target : _current + step * (frame + 1);
            samples[frame * 2] *= Math.Min(1, 1 - balance);
            samples[frame * 2 + 1] *= Math.Min(1, 1 + balance);
        }

        _current = target;
    }

    /// <summary>After a discontinuity there is nothing to ramp from.</summary>
    public void Reset() => _current = _target;

    public void Dispose()
    {
    }
}
