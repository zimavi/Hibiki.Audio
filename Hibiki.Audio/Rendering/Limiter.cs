namespace Hibiki.Audio.Rendering;

/// <summary>
/// Look-ahead peak limiter with a 0 dBFS ceiling and one gain for all channels. The output is the input delayed by
/// <see cref="LatencyFrames"/>; where nothing nearby exceeds the ceiling it is bit for bit the same. Input must be
/// finite. Allocates only when constructed.
/// </summary>
/// <remarks>
/// Each frame asks for the gain that would bring its peak to the ceiling. The lowest request of the last
/// latency + 1 frames applies at once and recovers exponentially, and that curve is averaged over the same window.
/// So the gain slides down ahead of a peak, and every value averaged for the peak's frame is low enough for it.
/// </remarks>
internal sealed class Limiter
{
    private const double ReleaseSeconds = 0.1; // time constant

    private readonly int _channels;
    private readonly int _window;
    private readonly double _recovery;
    private readonly float[] _delay;

    // The requests that can still become the window's lowest, ascending: a queue in a ring.
    private readonly long[] _lowestFrames;
    private readonly double[] _lowest;
    private int _lowestStart;
    private int _lowestCount;

    // The last window of the released gain, for the average.
    private readonly double[] _released;
    private double _sum;
    private int _reducedCount;

    private double _gain;
    private long _frame;

    public Limiter(AudioFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.Channels, nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.SampleRate, nameof(format));

        _channels = format.Channels;
        LatencyFrames = Math.Max(1, format.SampleRate / 200); // 5 ms
        _window = LatencyFrames + 1;
        _recovery = 1 - Math.Exp(-1 / (ReleaseSeconds * format.SampleRate));
        _delay = new float[LatencyFrames * _channels];
        _lowestFrames = new long[_window];
        _lowest = new double[_window];
        _released = new double[_window];
        Reset();
    }

    public int LatencyFrames { get; }

    public void Process(Span<float> samples)
    {
        for (var offset = 0; offset < samples.Length; offset += _channels)
        {
            var frame = samples.Slice(offset, _channels);

            var peak = 0f;
            foreach (var sample in frame)
                peak = Math.Max(peak, Math.Abs(sample));

            var gain = Advance(peak > 1 ? 1.0 / peak : 1);

            var delayed = _delay.AsSpan((int)(_frame % LatencyFrames) * _channels, _channels);
            for (var channel = 0; channel < _channels; channel++)
            {
                var leaving = delayed[channel];
                delayed[channel] = frame[channel];
                frame[channel] = leaving * gain;
            }

            _frame++;
        }
    }

    /// <summary>Forgets the delayed audio and any gain reduction.</summary>
    public void Reset()
    {
        Array.Clear(_delay);
        Array.Fill(_released, 1);
        _sum = _window;
        _reducedCount = 0;
        _lowestStart = 0;
        _lowestCount = 0;
        _gain = 1;
        _frame = 0;
    }

    /// <summary>Takes the current frame's request and returns the gain for the frame leaving the delay.</summary>
    private float Advance(double request)
    {
        if (_lowestCount > 0 && _lowestFrames[_lowestStart] <= _frame - _window)
        {
            _lowestStart = (_lowestStart + 1) % _window;
            _lowestCount--;
        }

        while (_lowestCount > 0 && _lowest[(_lowestStart + _lowestCount - 1) % _window] >= request)
            _lowestCount--;

        var end = (_lowestStart + _lowestCount) % _window;
        _lowestFrames[end] = _frame;
        _lowest[end] = request;
        _lowestCount++;

        var recovered = _gain + (1 - _gain) * _recovery;
        if (recovered > 1 - 1e-6) // an exponential never arrives, and bit-exactness needs exactly 1
            recovered = 1;

        _gain = Math.Min(_lowest[_lowestStart], recovered);

        var slot = (int)(_frame % _window);
        var old = _released[slot];
        _released[slot] = _gain;
        _sum += _gain - old;
        _reducedCount += (_gain < 1 ? 1 : 0) - (old < 1 ? 1 : 0);
        if (_reducedCount == 0)
            _sum = _window; // drops the rounding error the running sum picked up

        return _reducedCount == 0 ? 1 : (float)(_sum / _window);
    }
}
