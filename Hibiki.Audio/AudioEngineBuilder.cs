using Hibiki.Audio.Backends;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio;

/// <summary>
/// Collects what an <see cref="AudioEngine"/> is made of. An output backend is required, a decoder backend is only
/// needed to play files and streams (custom decoders need none). The backends' own packages add <c>Use...</c>
/// extension methods for themselves.
/// </summary>
public sealed class AudioEngineBuilder
{
    private IAudioOutputBackend? _output;
    private string? _deviceId;
    private IAudioDecoderBackend? _decoder;
    private ITimeStretcher? _stretcher;
    private AudioFormat _format = new(48000, 2);
    private TimeSpan _ring = TimeSpan.FromMilliseconds(500);
    private TimeSpan _prefill = TimeSpan.FromMilliseconds(100);
    private int _periodFrames = 512;

    /// <summary>
    /// The audio system to play through, and optionally the device (an id from <see cref="IAudioOutputBackend.GetDevices"/>;
    /// null for the system default). The engine owns the backend from here on: building disposes it if building fails,
    /// and disposing the engine disposes it.
    /// </summary>
    public AudioEngineBuilder UseOutput(IAudioOutputBackend output, string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
        _deviceId = deviceId;
        return this;
    }

    public AudioEngineBuilder UseDecoder(IAudioDecoderBackend decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _decoder = decoder;
        return this;
    }

    /// <summary>
    /// Makes <see cref="AudioEngine.KeepPitch"/> and <see cref="AudioEngine.PitchShift"/> available. The engine owns the
    /// stretcher from here on, as it does the output backend.
    /// </summary>
    public AudioEngineBuilder UseTimeStretcher(ITimeStretcher stretcher)
    {
        ArgumentNullException.ThrowIfNull(stretcher);
        _stretcher = stretcher;
        return this;
    }

    /// <summary>What every source is converted to and every processor sees. Default 48000 Hz, stereo.</summary>
    public AudioEngineBuilder WithFormat(AudioFormat format)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(format.SampleRate, 8000, nameof(format));
        ArgumentOutOfRangeException.ThrowIfLessThan(format.Channels, 1, nameof(format));
        _format = format;
        return this;
    }

    /// <summary>
    /// How much decoded audio the ring holds (default 500 ms), and how much of it must be there before playback starts
    /// or resumes after a gap (default 100 ms). A longer ring gives the decoder more slack; a longer prefill delays the
    /// start of every play, seek and recovery.
    /// </summary>
    public AudioEngineBuilder WithRing(TimeSpan length, TimeSpan prefill)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(length, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(prefill, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(prefill, length);
        _ring = length;
        _prefill = prefill;
        return this;
    }

    /// <summary>
    /// The block size, in frames (default 512): the device's callback size, and the most a processor is given at once.
    /// The device buffer is several of these; see the output backend.
    /// </summary>
    public AudioEngineBuilder WithPeriod(int frames)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 16);
        _periodFrames = frames;
        return this;
    }

    /// <summary>Opens the output device (stopped).</summary>
    /// <exception cref="InvalidOperationException">No output was given.</exception>
    /// <exception cref="AudioBackendException">The device cannot be opened.</exception>
    public AudioEngine Build()
    {
        if (_output is not { } output)
            throw new InvalidOperationException("An output backend is required: call UseOutput.");

        try
        {
            var ringFrames = Math.Max(_periodFrames, (int)(_ring.TotalSeconds * _format.SampleRate));
            var prefillFrames = Math.Min(ringFrames, Math.Max(1, (int)(_prefill.TotalSeconds * _format.SampleRate)));
            _stretcher?.Configure(_format, _periodFrames, SpeedStage.MaximumSpeed);
            return new AudioEngine(output, _deviceId, _decoder, _format, ringFrames, prefillFrames, _periodFrames, _stretcher);
        }
        catch
        {
            output.Dispose();
            _stretcher?.Dispose();
            throw;
        }
    }
}
