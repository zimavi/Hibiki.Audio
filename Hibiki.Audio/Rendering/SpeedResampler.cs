using Hibiki.Audio.Buffering;

namespace Hibiki.Audio.Rendering;

/// <summary>
/// Takes frames from the ring faster or slower than they are played, so that speed and pitch move together: a
/// windowed-sinc resampler. Belongs to the rendering thread; allocates nothing after construction.
/// </summary>
/// <remarks>
/// Until a speed other than 1 is asked for, frames go straight from the ring to the caller, bit for bit. From then until
/// <see cref="Reset"/> they pass through the filter, which reads a little ahead of what it gives out.
/// </remarks>
internal sealed class SpeedResampler
{
    public const double MinimumSpeed = 0.5;
    public const double MaximumSpeed = 2;

    private const int ZeroCrossings = 24; // on each side
    private const int TableSteps = 512; // per zero crossing

    // The most input frames the filter reaches to either side: it widens as the cut-off drops with the speed.
    private const int Reach = (int)(ZeroCrossings * MaximumSpeed);

    private static readonly float[] Kernel = CreateKernel();

    private readonly PcmRingBuffer _ring;
    private readonly int _channels;
    private readonly float[] _input; // the frames around _position; the first Reach are history
    private int _count; // frames in _input
    private double _position; // in _input, of the next frame to give out
    private double _speed = 1;
    private bool _active;
    private bool _fresh;

    public SpeedResampler(PcmRingBuffer ring, int channels, int maximumBlockSize)
    {
        _ring = ring;
        _channels = channels;
        _input = new float[((int)(maximumBlockSize * MaximumSpeed) + 2 * Reach + 2) * channels];
        Reset();
    }

    /// <summary>Forgets what it has read ahead and the audio before it.</summary>
    public void Reset()
    {
        Array.Clear(_input);
        _count = Reach;
        _position = Reach;
        _speed = 1;
        _active = false;
        _fresh = true;
    }

    /// <summary>Fills as much of <paramref name="output"/> as the ring allows.</summary>
    /// <param name="speed">Source frames per output frame, reached over the length of this call.</param>
    /// <param name="end">The ring position at which the stream ends, if that is known.</param>
    /// <returns>The frames given out, and how far along the source they took it, in frames.</returns>
    public (int Frames, double Advanced) Read(Span<float> output, double speed, long? end)
    {
        var frames = output.Length / _channels;

        // A new stream starts at the chosen speed, with no glide up to it.
        if (_fresh)
        {
            _speed = speed;
            _fresh = false;
        }

        _active |= speed != 1;

        if (!_active)
        {
            var read = _ring.Read(output[..(Limit(frames, end) * _channels)]);
            Remember(output[..(read * _channels)]);
            return (read, read);
        }

        var wanted = (int)Math.Ceiling(_position + frames * Math.Max(speed, _speed)) + Reach + 1 - _count;
        wanted = Math.Min(wanted, _input.Length / _channels - _count);
        if (wanted > 0)
            _count += _ring.Read(_input.AsSpan(_count * _channels, Limit(wanted, end) * _channels));

        var ended = end == _ring.ReadPosition;
        var start = _position;
        var step = (speed - _speed) / frames;
        var done = 0;
        while (done < frames)
        {
            var ratio = _speed + step * (done + 1);
            var cutoff = Math.Min(1, 1 / ratio); // keeps what is above the new Nyquist from folding back
            var reach = (int)Math.Ceiling(ZeroCrossings / cutoff);
            var at = (int)_position;

            // Past the end of the stream there is only silence to look at; before it, wait for more.
            if (ended ? _position >= _count : at + reach >= _count)
                break;

            Interpolate(output.Slice(done * _channels, _channels), at, reach, cutoff);
            _position += ratio;
            done++;
        }

        _speed = speed;
        var advanced = _position - start;

        // Drop what is too far back to matter again.
        var drop = Math.Min((int)_position - Reach, _count);
        if (drop > 0)
        {
            _input.AsSpan(drop * _channels, (_count - drop) * _channels).CopyTo(_input);
            _count -= drop;
            _position -= drop;
        }

        return (done, advanced);
    }

    private int Limit(int frames, long? end) =>
        end is { } at ? (int)Math.Clamp(at - _ring.ReadPosition, 0, frames) : frames;

    // While not active, the last frames given out are the history the filter will need.
    private void Remember(ReadOnlySpan<float> played)
    {
        var history = _input.AsSpan(0, Reach * _channels);
        if (played.Length >= history.Length)
        {
            played[^history.Length..].CopyTo(history);
            return;
        }

        history[played.Length..].CopyTo(history);
        played.CopyTo(history[^played.Length..]);
    }

    private void Interpolate(Span<float> frame, int at, int reach, double cutoff)
    {
        frame.Clear();
        var first = Math.Max(0, at - reach + 1);
        var last = Math.Min(_count - 1, at + reach);
        for (var i = first; i <= last; i++)
        {
            var x = Math.Abs(i - _position) * cutoff * TableSteps;
            var index = (int)x;
            if (index >= ZeroCrossings * TableSteps)
                continue;

            var weight = (float)((Kernel[index] + (Kernel[index + 1] - Kernel[index]) * (x - index)) * cutoff);
            var offset = i * _channels;
            for (var channel = 0; channel < frame.Length; channel++)
                frame[channel] += _input[offset + channel] * weight;
        }
    }

    // One side of a sinc under a Kaiser window.
    private static float[] CreateKernel()
    {
        const double Beta = 9;
        var table = new float[ZeroCrossings * TableSteps + 1];
        for (var i = 0; i < table.Length - 1; i++)
        {
            var x = (double)i / TableSteps;
            var sinc = i == 0 ? 1 : i % TableSteps == 0 ? 0 : Math.Sin(Math.PI * x) / (Math.PI * x);
            var edge = x / ZeroCrossings;
            table[i] = (float)(sinc * Bessel(Beta * Math.Sqrt(1 - edge * edge)) / Bessel(Beta));
        }

        return table;
    }

    private static double Bessel(double x)
    {
        double sum = 1, term = 1;
        for (var k = 1; k < 40; k++)
        {
            term *= x / (2 * k) * (x / (2 * k));
            sum += term;
        }

        return sum;
    }
}
