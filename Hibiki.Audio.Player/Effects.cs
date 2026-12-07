using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Player;

// Deliberately crude effects, there to be heard coming and going.

/// <summary>Two one-pole low-passes at 500 Hz in a row: clearly muffled.</summary>
internal sealed class LowPass : IAudioProcessor
{
    private float _amount;
    private float[] _state = [];

    public void Prepare(AudioFormat format, int maximumBlockSize)
    {
        _amount = 1 - MathF.Exp(-2 * MathF.PI * 500 / format.SampleRate);
        _state = new float[format.Channels * 2];
    }

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var channel = i % context.Channels * 2;
            _state[channel] += _amount * (samples[i] - _state[channel]);
            _state[channel + 1] += _amount * (_state[channel] - _state[channel + 1]);
            samples[i] = _state[channel + 1];
        }
    }

    public void Reset() => Array.Clear(_state);

    public void Dispose()
    {
    }
}

/// <summary>A 300 ms echo that repeats and fades.</summary>
internal sealed class Echo : IAudioProcessor
{
    private float[] _line = [];
    private int _position;

    public void Prepare(AudioFormat format, int maximumBlockSize) =>
        _line = new float[format.SampleRate * 3 / 10 * format.Channels];

    public void Process(Span<float> samples, in AudioProcessingContext context)
    {
        for (var i = 0; i < samples.Length; i++)
        {
            var delayed = _line[_position];
            _line[_position] = samples[i] + delayed * 0.45f;
            samples[i] += delayed * 0.5f;
            _position = (_position + 1) % _line.Length;
        }
    }

    public void Reset()
    {
        Array.Clear(_line);
        _position = 0;
    }

    public void Dispose()
    {
    }
}
