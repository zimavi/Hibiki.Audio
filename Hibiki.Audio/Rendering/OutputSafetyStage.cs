namespace Hibiki.Audio.Rendering;

/// <summary>
/// The engine's last word after every registered processor and tap: replaces NaN and infinity with silence, applies
/// the volume, limits to 0 dBFS and clamps what rounding leaves over. <see cref="Process"/> and <see cref="Reset"/>
/// belong to the rendering thread and allocate nothing; <see cref="Volume"/> may be set from any thread.
/// </summary>
internal sealed class OutputSafetyStage
{
    private readonly int _channels;
    private readonly int _rampFrames;
    private readonly Limiter _limiter;
    private volatile float _volume = 1;
    private float _current = 1;
    private float _rampTarget = 1;
    private float _rampStep;
    private int _rampLeft;

    public OutputSafetyStage(AudioFormat format)
    {
        _limiter = new Limiter(format);
        _channels = format.Channels;
        _rampFrames = Math.Max(1, format.SampleRate / 200); // 5 ms
    }

    /// <summary>Linear factor; above 1 boosts and leaves the peaks to the limiter. A change ramps over 5 ms.</summary>
    public float Volume
    {
        get => _volume;
        set
        {
            if (!float.IsFinite(value) || value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Volume must be zero or more.");

            _volume = value;
        }
    }

    /// <summary>How far the output runs behind the input.</summary>
    public int LatencyFrames => _limiter.LatencyFrames;

    public void Process(Span<float> samples)
    {
        var volume = _volume;
        if (volume != _rampTarget)
        {
            _rampTarget = volume;
            _rampStep = (volume - _current) / _rampFrames;
            _rampLeft = _rampFrames;
        }

        for (var offset = 0; offset < samples.Length; offset += _channels)
        {
            if (_rampLeft > 0)
                _current = --_rampLeft == 0 ? _rampTarget : _current + _rampStep;

            foreach (ref var sample in samples.Slice(offset, _channels))
            {
                // Checking the product also catches a huge sample that the volume pushed to infinity.
                var scaled = sample * _current;
                sample = float.IsFinite(scaled) ? scaled : 0;
            }
        }

        _limiter.Process(samples);

        foreach (ref var sample in samples)
            sample = Math.Clamp(sample, -1, 1);
    }

    /// <summary>After a discontinuity: empties the limiter, and the volume applies without a ramp.</summary>
    public void Reset()
    {
        _current = _rampTarget = _volume;
        _rampLeft = 0;
        _limiter.Reset();
    }
}
