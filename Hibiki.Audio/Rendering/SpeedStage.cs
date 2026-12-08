using Hibiki.Audio.Backends;
using Hibiki.Audio.Buffering;

namespace Hibiki.Audio.Rendering;

/// <summary>
/// Takes frames from the ring faster or slower than they are played. On its own it is a windowed-sinc resampler, where
/// speed and pitch move together; with an <see cref="ITimeStretcher"/> they can be set apart. Belongs to the rendering
/// thread; allocates nothing after construction.
/// </summary>
/// <remarks>
/// Until a speed other than 1 or the stretcher is asked for, frames go straight from the ring to the caller, bit for bit.
/// From then until <see cref="Reset"/> they pass through a buffer, which holds some audio around the position reached.
/// Resampler and stretcher both work from there, so changing between them does not move the position.
/// </remarks>
internal sealed class SpeedStage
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
    private readonly ITimeStretcher? _stretcher;
    private readonly float[] _input; // the frames around _position; Reach of history before it
    private readonly float[] _other; // the side being faded to or from
    private int _count; // frames in _input
    private double _position; // in _input, of the next frame to give out
    private double _speed = 1;
    private bool _active;
    private bool _fresh;
    private bool _stretching;
    private int _fed; // while stretching: the first frame in _input the stretcher has not been given

    /// <param name="stretcher">Already configured, or null.</param>
    public SpeedStage(PcmRingBuffer ring, int channels, int maximumBlockSize, ITimeStretcher? stretcher = null)
    {
        _ring = ring;
        _channels = channels;
        _stretcher = stretcher;
        var lead = stretcher?.GetLead(MaximumSpeed) ?? 0;
        _input = new float[(lead + (int)(maximumBlockSize * MaximumSpeed) + 3 * Reach + 2) * channels];
        _other = new float[maximumBlockSize * channels];
        Reset();
    }

    /// <summary>The frames the ring should hold before a stream starts, so that the stretcher can start with it.</summary>
    public int GetStartFrames(double speed) => _stretcher?.GetLead(speed) ?? 0;

    /// <summary>Forgets what it has read ahead and the audio before it.</summary>
    public void Reset()
    {
        Array.Clear(_input);
        _count = Reach;
        _position = Reach;
        _speed = 1;
        _active = false;
        _fresh = true;
        _stretching = false;
    }

    /// <summary>Fills as much of <paramref name="output"/> as the ring allows.</summary>
    /// <param name="speed">Source frames per output frame.</param>
    /// <param name="end">The ring position at which the stream ends, if that is known.</param>
    /// <param name="stretch">Use the stretcher, which there must be. Without it the pitch follows the speed.</param>
    /// <param name="pitch">The stretcher's frequency factor.</param>
    /// <returns>The frames given out, and how far along the source they took it, in frames.</returns>
    public (int Frames, double Advanced) Read(
        Span<float> output, double speed, long? end, bool stretch = false, double pitch = 1)
    {
        var frames = output.Length / _channels;
        stretch &= _stretcher is not null;

        // A new stream starts at the chosen speed, with no glide up to it.
        if (_fresh)
        {
            _speed = speed;
        }

        _active |= stretch || speed != 1;

        if (!_active)
        {
            var read = _ring.Read(output[..(Limit(frames, end) * _channels)]);
            Remember(output[..(read * _channels)]);
            _fresh &= read == 0;
            return (read, read);
        }

        var lead = stretch || _stretching ? _stretcher!.GetLead(speed) : 0;
        var ahead = Math.Max(frames * Math.Max(speed, _speed) + Reach, frames * speed + lead);
        var wanted = Math.Min((int)Math.Ceiling(_position + ahead) + 1, _input.Length / _channels - Reach) - _count;
        if (wanted > 0)
            _count += _ring.Read(_input.AsSpan(_count * _channels, Limit(wanted, end) * _channels));

        var ended = end == _ring.ReadPosition;
        var start = _position;
        var entering = false;

        // The stretcher starts once its lead is there, and the resampler carries on until then.
        if (stretch && !_stretching)
        {
            var from = (int)_position;
            if (from + lead <= _count || (ended && from < _count))
            {
                _stretcher!.Prime(Input(from, from + lead), speed, pitch);
                _fed = from + lead;
                _stretching = true;
                entering = !_fresh; // there is nothing to fade from at the start of a stream
            }
        }

        var done = _stretching
            ? Stretch(output, speed, pitch, lead, ended, entering, leaving: !stretch)
            : Resample(output, ref _position, _speed, speed, ended);

        _speed = speed;
        _fresh &= done == 0;
        var advanced = _position - start;

        // Drop what is too far back to matter again.
        var drop = Math.Min((int)_position - Reach, _count);
        if (drop > 0)
        {
            _input.AsSpan(drop * _channels, (_count - drop) * _channels).CopyTo(_input);
            _count -= drop;
            _position -= drop;
            _fed -= drop;
        }

        return (done, advanced);
    }

    private int Stretch(
        Span<float> output, double speed, double pitch, int lead, bool ended, bool entering, bool leaving)
    {
        // As far as the input allows: past the end of the stream there is silence to feed, before it there is not.
        var possible = ended
            ? Math.Ceiling((_count - _position) / speed)
            : Math.Floor((_count - lead - _position) / speed);
        var frames = (int)Math.Clamp(possible, 0, output.Length / _channels);
        if (frames > 0)
        {
            var next = _position + frames * speed;
            var to = Math.Max(_fed, (int)next + lead);
            if (ended)
                to = Math.Min(to, _input.Length / _channels);
            else
                to = Math.Max(_fed, Math.Min(to, _count));

            output = output[..(frames * _channels)];
            _stretcher!.Process(Input(_fed, to), output, pitch);
            _fed = to;

            if (entering || leaving)
            {
                var other = _other.AsSpan(0, output.Length);
                other.Clear();
                var position = _position;
                Resample(other, ref position, speed, speed, ended: true);
                CrossFade(output, other, toStretched: entering);
            }

            _position = next;
        }

        _stretching = !leaving;
        return frames;
    }

    private int Resample(Span<float> output, ref double position, double from, double to, bool ended)
    {
        var frames = output.Length / _channels;
        var step = (to - from) / frames;
        var done = 0;
        while (done < frames)
        {
            var ratio = from + step * (done + 1);
            var cutoff = Math.Min(1, 1 / ratio); // keeps what is above the new Nyquist from folding back
            var reach = (int)Math.Ceiling(ZeroCrossings / cutoff);
            var at = (int)position;

            // Past the end of the stream there is only silence to look at; before it, wait for more.
            if (ended ? position >= _count : at + reach >= _count)
                break;

            Interpolate(output.Slice(done * _channels, _channels), position, reach, cutoff);
            position += ratio;
            done++;
        }

        return done;
    }

    // The frames from one index of _input to another, silent where there is no audio yet.
    private ReadOnlySpan<float> Input(int from, int to)
    {
        if (to > _count)
            _input.AsSpan(_count * _channels, (to - _count) * _channels).Clear();

        return _input.AsSpan(from * _channels, (to - from) * _channels);
    }

    private void CrossFade(Span<float> stretched, ReadOnlySpan<float> resampled, bool toStretched)
    {
        var frames = stretched.Length / _channels;
        for (var i = 0; i < stretched.Length; i++)
        {
            var passed = (i / _channels + 1f) / frames;
            var weight = toStretched ? passed : 1 - passed;
            stretched[i] = stretched[i] * weight + resampled[i] * (1 - weight);
        }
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

    private void Interpolate(Span<float> frame, double position, int reach, double cutoff)
    {
        frame.Clear();
        var at = (int)position;
        var first = Math.Max(0, at - reach + 1);
        var last = Math.Min(_count - 1, at + reach);
        for (var i = first; i <= last; i++)
        {
            var x = Math.Abs(i - position) * cutoff * TableSteps;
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
