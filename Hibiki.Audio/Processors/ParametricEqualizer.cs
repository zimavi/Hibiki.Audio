using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Processors;

/// <summary>
/// A parametric equalizer of up to <see cref="MaximumBands"/> bands, applied alike to every channel. It may be changed
/// from any thread; a change is spread over the next block so that it does not click.
/// </summary>
/// <remarks>
/// The filters are the biquads of Robert Bristow-Johnson's Audio EQ Cookbook. Every band owns a fixed number of them,
/// the unused ones passing audio unchanged, so that any list can be reached from any other by moving coefficients in a
/// straight line, which keeps each filter stable on the way.
/// </remarks>
public sealed class ParametricEqualizer : IAudioProcessor
{
    public const int MaximumBands = 32;

    private const int SectionsPerBand = 4; // 48 dB per octave
    private const int Sections = MaximumBands * SectionsPerBand;
    private const double MaximumGainDb = 60;

    private readonly Lock _gate = new(); // between the setters only, the audio thread never takes it
    private EqualizerBand[] _bands = [];
    private double _preampDb;
    private bool _autoPreamp = true;
    private int _sampleRate; // 0 until Prepare
    private volatile Settings? _target;

    // Owned by the audio thread once prepared.
    private readonly Biquad[] _current = new Biquad[Sections];
    private Settings? _applied;
    private double _gain = 1;
    private double[] _state = []; // two values per section and channel
    private int _channels;

    public ParametricEqualizer() => Array.Fill(_current, Biquad.Identity);

    /// <summary>
    /// The bands, in the order they are applied. Setting replaces all of them; the list is copied.
    /// </summary>
    /// <exception cref="ArgumentException">More than <see cref="MaximumBands"/> bands, or a null one.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A band has a value out of range.</exception>
    public IReadOnlyList<EqualizerBand> Bands
    {
        get
        {
            lock (_gate) return Array.AsReadOnly(_bands);
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            EqualizerBand[] bands = [.. value];
            if (bands.Length > MaximumBands)
                throw new ArgumentException($"At most {MaximumBands} bands.", nameof(value));

            foreach (var band in bands)
                Validate(band);

            lock (_gate)
            {
                _bands = bands;
                Publish();
            }
        }
    }

    /// <summary>
    /// Gain in dB before the filters, -60 to 60. With <see cref="AutoPreamp"/> it is added to the automatic reduction.
    /// </summary>
    public double PreampDb
    {
        get
        {
            lock (_gate) return _preampDb;
        }
        set
        {
            if (!(value >= -MaximumGainDb && value <= MaximumGainDb))
                throw new ArgumentOutOfRangeException(nameof(value), value, "The preamp must be between -60 and 60 dB.");

            lock (_gate)
            {
                _preampDb = value;
                Publish();
            }
        }
    }

    /// <summary>
    /// Turns the audio down by the highest point of the bands' combined response, never up. On by default. This holds
    /// for steady tones; a transient can still overshoot, which the engine's limiter catches.
    /// </summary>
    public bool AutoPreamp
    {
        get
        {
            lock (_gate) return _autoPreamp;
        }
        set
        {
            lock (_gate)
            {
                _autoPreamp = value;
                Publish();
            }
        }
    }

    /// <summary>What the bands do at a frequency, in dB, without the preamp. For drawing the curve.</summary>
    public double GetResponseDb(double frequency, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (!(frequency >= 0 && frequency <= sampleRate / 2.0))
            throw new ArgumentOutOfRangeException(nameof(frequency), frequency, "From 0 to half the sample rate.");

        EqualizerBand[] bands;
        lock (_gate) bands = _bands;
        return ResponseDb(Design(bands, sampleRate), frequency, sampleRate);
    }

    /// <summary>The whole preamp applied at a sample rate, in dB: <see cref="PreampDb"/> and the automatic part.</summary>
    public double GetPreampDb(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        lock (_gate)
            return TotalPreampDb(Design(_bands, sampleRate), sampleRate);
    }

    public void Prepare(AudioFormat format, int maximumBlockSize)
    {
        lock (_gate)
        {
            _sampleRate = format.SampleRate;
            _channels = format.Channels;
            _state = new double[Sections * 2 * format.Channels];
            Publish();
        }

        Reset();
    }

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        var target = _target;
        if (target is null)
            return;

        var changed = !ReferenceEquals(target, _applied);
        var frames = context.FrameCount;
        var channels = _channels;

        if (_gain != 1 || target.Gain != 1)
        {
            var step = (target.Gain - _gain) / frames;
            for (var frame = 0; frame < frames; frame++)
            {
                var gain = (float)(_gain + step * (frame + 1));
                foreach (ref var sample in samples.Slice(frame * channels, channels))
                    sample *= gain;
            }

            _gain = target.Gain;
        }

        for (var section = 0; section < Sections; section++)
        {
            var from = _current[section];
            var to = changed ? target.Filters[section] : from;
            if (from.IsIdentity && to.IsIdentity)
                continue;

            var step = (to - from) * (1.0 / frames);
            for (var channel = 0; channel < channels; channel++)
            {
                var index = (section * channels + channel) * 2;
                var z1 = _state[index];
                var z2 = _state[index + 1];
                var filter = from;

                for (var i = channel; i < frames * channels; i += channels)
                {
                    filter += step;
                    double x = samples[i];
                    var y = filter.B0 * x + z1;
                    z1 = filter.B1 * x - filter.A1 * y + z2;
                    z2 = filter.B2 * x - filter.A2 * y;
                    samples[i] = (float)y;
                }

                // Denormals are slow, and one bad sample must not stay in the filter for good.
                var keep = !to.IsIdentity;
                _state[index] = keep && double.IsFinite(z1) && Math.Abs(z1) > 1e-25 ? z1 : 0;
                _state[index + 1] = keep && double.IsFinite(z2) && Math.Abs(z2) > 1e-25 ? z2 : 0;
            }

            _current[section] = to;
        }

        _applied = target;
    }

    /// <summary>Forgets the filters' history and takes the latest settings at once.</summary>
    public void Reset()
    {
        Array.Clear(_state);

        var target = _target;
        if (target is null)
            return;

        target.Filters.CopyTo(_current, 0);
        _gain = target.Gain;
        _applied = target;
    }

    public void Dispose()
    {
    }

    // Caller holds _gate. All the work is done here, on the caller's thread.
    private void Publish()
    {
        if (_sampleRate == 0)
            return;

        var filters = Design(_bands, _sampleRate);
        _target = new Settings(filters, Math.Pow(10, TotalPreampDb(filters, _sampleRate) / 20));
    }

    // Caller holds _gate.
    private double TotalPreampDb(Biquad[] filters, int sampleRate) =>
        _preampDb - (_autoPreamp ? PeakDb(filters, _bands, sampleRate) : 0);

    private static void Validate(EqualizerBand band)
    {
        if (band is null)
            throw new ArgumentException("A band is null.", nameof(band));
        if (!Enum.IsDefined(band.Type))
            throw new ArgumentOutOfRangeException(nameof(band), band.Type, "Unknown filter type.");
        if (!(band.Frequency > 0 && double.IsFinite(band.Frequency)))
            throw new ArgumentOutOfRangeException(nameof(band), band.Frequency, "The frequency must be above 0 Hz.");
        if (!(band.GainDb >= -MaximumGainDb && band.GainDb <= MaximumGainDb))
            throw new ArgumentOutOfRangeException(nameof(band), band.GainDb, "The gain must be between -60 and 60 dB.");
        if (!(band.Q >= 0.01 && band.Q <= 100))
            throw new ArgumentOutOfRangeException(nameof(band), band.Q, "Q must be between 0.01 and 100.");
        if (band.Slope is not (12 or 24 or 36 or 48))
            throw new ArgumentOutOfRangeException(nameof(band), band.Slope, "The slope must be 12, 24, 36 or 48.");
    }

    private static Biquad[] Design(EqualizerBand[] bands, int sampleRate)
    {
        var filters = new Biquad[Sections];
        Array.Fill(filters, Biquad.Identity);

        for (var i = 0; i < bands.Length; i++)
        {
            var band = bands[i];
            if (!band.Enabled || band.Frequency >= sampleRate / 2.0)
                continue;

            var w = 2 * Math.PI * band.Frequency / sampleRate;
            if (band.Type is not (EqualizerFilterType.LowPass or EqualizerFilterType.HighPass))
            {
                filters[i * SectionsPerBand] = Design(band.Type, w, band.Q, band.GainDb);
                continue;
            }

            // A Butterworth filter of this order, one biquad per 12 dB. The first has the highest Q, which the band's
            // own Q scales.
            var count = band.Slope / 12;
            for (var k = 0; k < count; k++)
            {
                var q = 1 / (2 * Math.Sin((2 * k + 1) * Math.PI / (4 * count)));
                if (k == 0)
                    q *= band.Q / EqualizerBand.DefaultQ;

                filters[i * SectionsPerBand + k] = Design(band.Type, w, q, 0);
            }
        }

        return filters;
    }

    private static Biquad Design(EqualizerFilterType type, double w, double q, double gainDb)
    {
        if (gainDb == 0 && type is EqualizerFilterType.Peak or EqualizerFilterType.LowShelf or EqualizerFilterType.HighShelf)
            return Biquad.Identity;

        var cos = Math.Cos(w);
        var alpha = Math.Sin(w) / (2 * q);
        var a = Math.Pow(10, gainDb / 40);
        var shelf = 2 * Math.Sqrt(a) * alpha;

        return type switch
        {
            EqualizerFilterType.Peak => Biquad.Normalized(
                1 + alpha * a, -2 * cos, 1 - alpha * a,
                1 + alpha / a, -2 * cos, 1 - alpha / a),
            EqualizerFilterType.LowShelf => Biquad.Normalized(
                a * (a + 1 - (a - 1) * cos + shelf),
                2 * a * (a - 1 - (a + 1) * cos),
                a * (a + 1 - (a - 1) * cos - shelf),
                a + 1 + (a - 1) * cos + shelf,
                -2 * (a - 1 + (a + 1) * cos),
                a + 1 + (a - 1) * cos - shelf),
            EqualizerFilterType.HighShelf => Biquad.Normalized(
                a * (a + 1 + (a - 1) * cos + shelf),
                -2 * a * (a - 1 + (a + 1) * cos),
                a * (a + 1 + (a - 1) * cos - shelf),
                a + 1 - (a - 1) * cos + shelf,
                2 * (a - 1 - (a + 1) * cos),
                a + 1 - (a - 1) * cos - shelf),
            EqualizerFilterType.LowPass => Biquad.Normalized(
                (1 - cos) / 2, 1 - cos, (1 - cos) / 2,
                1 + alpha, -2 * cos, 1 - alpha),
            EqualizerFilterType.HighPass => Biquad.Normalized(
                (1 + cos) / 2, -(1 + cos), (1 + cos) / 2,
                1 + alpha, -2 * cos, 1 - alpha),
            _ => Biquad.Normalized( // notch
                1, -2 * cos, 1,
                1 + alpha, -2 * cos, 1 - alpha),
        };
    }

    private static double ResponseDb(Biquad[] filters, double frequency, int sampleRate)
    {
        var w = 2 * Math.PI * frequency / sampleRate;
        var z1 = System.Numerics.Complex.FromPolarCoordinates(1, -w);
        var z2 = z1 * z1;
        var magnitude = 1.0;

        foreach (var filter in filters)
        {
            if (!filter.IsIdentity)
                magnitude *= (filter.B0 + filter.B1 * z1 + filter.B2 * z2).Magnitude / (1 + filter.A1 * z1 + filter.A2 * z2).Magnitude;
        }

        return 20 * Math.Log10(Math.Max(magnitude, 1e-12));
    }

    // The highest point of the response, or 0 if it nowhere rises above that: a search on a logarithmic grid and at the
    // bands' own frequencies, narrowed down around each local maximum.
    private static double PeakDb(Biquad[] filters, EqualizerBand[] bands, int sampleRate)
    {
        if (Array.TrueForAll(filters, f => f.IsIdentity))
            return 0;

        const int Points = 512;
        var nyquist = sampleRate / 2.0;
        var grid = new List<double>(Points + MaximumBands + 1) { 0 };
        for (var i = 0; i < Points; i++)
            grid.Add(Math.Min(nyquist, Math.Pow(nyquist, i / (Points - 1.0)))); // 1 Hz to Nyquist

        grid.AddRange(bands.Where(b => b.Enabled && b.Frequency < nyquist).Select(b => b.Frequency));
        grid.Sort();

        var values = grid.ConvertAll(f => ResponseDb(filters, f, sampleRate));
        var peak = 0.0;
        for (var i = 0; i < grid.Count; i++)
        {
            peak = Math.Max(peak, values[i]);
            var left = Math.Max(i - 1, 0);
            var right = Math.Min(i + 1, grid.Count - 1);
            if (values[i] <= 0 || values[i] < values[left] || values[i] < values[right])
                continue;

            double low = grid[left], high = grid[right];
            for (var step = 0; step < 30; step++)
            {
                var third = (high - low) / 3;
                var first = ResponseDb(filters, low + third, sampleRate);
                var second = ResponseDb(filters, high - third, sampleRate);
                peak = Math.Max(peak, Math.Max(first, second));
                if (first < second)
                    low += third;
                else
                    high -= third;
            }
        }

        return peak;
    }

    private sealed record Settings(Biquad[] Filters, double Gain);

    // y = B0 x + B1 x1 + B2 x2 - A1 y1 - A2 y2
    private readonly record struct Biquad(double B0, double B1, double B2, double A1, double A2)
    {
        public static Biquad Identity => new(1, 0, 0, 0, 0);

        public bool IsIdentity => B0 == 1 && B1 == 0 && B2 == 0 && A1 == 0 && A2 == 0;

        public static Biquad Normalized(double b0, double b1, double b2, double a0, double a1, double a2) =>
            new(b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);

        public static Biquad operator +(Biquad x, Biquad y) =>
            new(x.B0 + y.B0, x.B1 + y.B1, x.B2 + y.B2, x.A1 + y.A1, x.A2 + y.A2);

        public static Biquad operator -(Biquad x, Biquad y) =>
            new(x.B0 - y.B0, x.B1 - y.B1, x.B2 - y.B2, x.A1 - y.A1, x.A2 - y.A2);

        public static Biquad operator *(Biquad x, double f) =>
            new(x.B0 * f, x.B1 * f, x.B2 * f, x.A1 * f, x.A2 * f);
    }
}
