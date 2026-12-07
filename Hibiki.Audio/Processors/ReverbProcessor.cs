using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Processors;

/// <summary>
/// A room reverb: Freeverb, by Jezar at Dreampoint (public domain). The settings may be changed from any thread; a change
/// is spread over the next block so that it does not click.
/// </summary>
/// <remarks>
/// It acts on mono and on the first two channels of anything wider; the other channels pass unchanged. The reverb is
/// only heard while audio runs through it, so what is still ringing when the source ends is cut off.
/// </remarks>
public sealed class ReverbProcessor : IAudioProcessor
{
    // Freeverb's own tuning: delay lengths in samples at 44.1 kHz, the right side a little longer, and its scales.
    private static readonly int[] CombTunings = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] AllPassTunings = [556, 441, 341, 225];
    private const int StereoSpread = 23;
    private const float InputGain = 0.015f;
    private const float AllPassFeedback = 0.5f;
    private const float WetScale = 3;
    private const float DampingScale = 0.4f;
    private const float RoomScale = 0.28f;
    private const float RoomOffset = 0.7f;

    private volatile float _roomSize = 0.5f;
    private volatile float _damping = 0.5f;
    private volatile float _wet = 0.1f;
    private volatile float _dry = 1;
    private volatile float _width = 1;

    private Settings _current;
    private Side[] _sides = []; // one for mono, two otherwise; empty until Prepare

    /// <summary>0 to 1: how long the reverb takes to die away. 0.5 by default.</summary>
    public float RoomSize
    {
        get => _roomSize;
        set => _roomSize = Checked(value);
    }

    /// <summary>0 to 1: how quickly the high frequencies die away. 0.5 by default.</summary>
    public float Damping
    {
        get => _damping;
        set => _damping = Checked(value);
    }

    /// <summary>0 to 1: the level of the reverb. 0.1 by default.</summary>
    public float Wet
    {
        get => _wet;
        set => _wet = Checked(value);
    }

    /// <summary>0 to 1: the level of the original, 1 (the default) leaving it as it is.</summary>
    public float Dry
    {
        get => _dry;
        set => _dry = Checked(value);
    }

    /// <summary>0 to 1: how far apart the reverb's two sides are. 1 by default. No effect on mono.</summary>
    public float Width
    {
        get => _width;
        set => _width = Checked(value);
    }

    public void Prepare(AudioFormat format, int maximumBlockSize)
    {
        var scale = format.SampleRate / 44100.0;
        _sides = new Side[Math.Min(format.Channels, 2)];
        for (var i = 0; i < _sides.Length; i++)
            _sides[i] = new Side(scale, i * StereoSpread);

        Reset();
    }

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        if (_sides.Length == 0)
            return;

        var channels = context.Channels;
        var stereo = _sides.Length == 2;
        var target = Target();
        var step = (target - _current) * (1f / context.FrameCount);
        var now = _current;

        for (var frame = 0; frame < context.FrameCount; frame++)
        {
            now += step;
            var offset = frame * channels;
            var left = samples[offset];
            var right = stereo ? samples[offset + 1] : left;

            var input = (left + right) * InputGain;
            if (!float.IsFinite(input))
                input = 0; // a bad sample would circle in the delay lines for good

            var wetLeft = _sides[0].Next(input, now.Feedback, now.Damping);
            if (!stereo)
            {
                samples[offset] = left * now.Dry + wetLeft * now.Wet;
                continue;
            }

            var wetRight = _sides[1].Next(input, now.Feedback, now.Damping);
            var same = now.Wet * (0.5f + now.Width / 2);
            var other = now.Wet * (0.5f - now.Width / 2);
            samples[offset] = left * now.Dry + wetLeft * same + wetRight * other;
            samples[offset + 1] = right * now.Dry + wetRight * same + wetLeft * other;
        }

        _current = target;
    }

    /// <summary>Silences the room and takes the latest settings at once.</summary>
    public void Reset()
    {
        foreach (var side in _sides)
            side.Clear();

        _current = Target();
    }

    public void Dispose()
    {
    }

    private Settings Target() => new(
        _roomSize * RoomScale + RoomOffset,
        _damping * DampingScale,
        _wet * WetScale,
        _dry,
        _width);

    private static float Checked(float value) =>
        value >= 0 && value <= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "The value must be between 0 and 1.");

    private static float Flushed(float value) => MathF.Abs(value) < 1e-20f ? 0 : value; // denormals are slow

    private readonly record struct Settings(float Feedback, float Damping, float Wet, float Dry, float Width)
    {
        public static Settings operator +(Settings x, Settings y) =>
            new(x.Feedback + y.Feedback, x.Damping + y.Damping, x.Wet + y.Wet, x.Dry + y.Dry, x.Width + y.Width);

        public static Settings operator -(Settings x, Settings y) =>
            new(x.Feedback - y.Feedback, x.Damping - y.Damping, x.Wet - y.Wet, x.Dry - y.Dry, x.Width - y.Width);

        public static Settings operator *(Settings x, float f) =>
            new(x.Feedback * f, x.Damping * f, x.Wet * f, x.Dry * f, x.Width * f);
    }

    // One side of the room: eight damped comb filters next to each other, then four all-pass filters in a row.
    private sealed class Side
    {
        private readonly float[][] _combs;
        private readonly int[] _combAt = new int[CombTunings.Length];
        private readonly float[] _lowPass = new float[CombTunings.Length];
        private readonly float[][] _allPasses;
        private readonly int[] _allPassAt = new int[AllPassTunings.Length];

        public Side(double scale, int spread)
        {
            _combs = [.. CombTunings.Select(length => new float[Math.Max(1, (int)((length + spread) * scale))])];
            _allPasses = [.. AllPassTunings.Select(length => new float[Math.Max(1, (int)((length + spread) * scale))])];
        }

        public float Next(float input, float feedback, float damping)
        {
            var output = 0f;
            for (var i = 0; i < _combs.Length; i++)
            {
                var line = _combs[i];
                var at = _combAt[i];
                var delayed = line[at];
                var low = Flushed(delayed * (1 - damping) + _lowPass[i] * damping);
                _lowPass[i] = low;
                line[at] = Flushed(input + low * feedback);
                _combAt[i] = at + 1 == line.Length ? 0 : at + 1;
                output += delayed;
            }

            for (var i = 0; i < _allPasses.Length; i++)
            {
                var line = _allPasses[i];
                var at = _allPassAt[i];
                var delayed = line[at];
                line[at] = Flushed(output + delayed * AllPassFeedback);
                _allPassAt[i] = at + 1 == line.Length ? 0 : at + 1;
                output = delayed - output;
            }

            return output;
        }

        public void Clear()
        {
            foreach (var line in _combs)
                Array.Clear(line);
            foreach (var line in _allPasses)
                Array.Clear(line);

            Array.Clear(_lowPass);
            Array.Clear(_combAt);
            Array.Clear(_allPassAt);
        }
    }
}
