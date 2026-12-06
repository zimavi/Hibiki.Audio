using Hibiki.Audio.Backends;

namespace Hibiki.Audio.Tests;

/// <summary>A decoder of a sine whose sample at source frame n is a function of n alone, so tests can tell where they are.</summary>
internal sealed class ToneDecoder(AudioFormat format, long? length = 48000, bool canSeek = true, double frequency = 440) : IAudioDecoder
{
    private long _frame;

    public bool Disposed { get; private set; }

    public AudioSourceInfo Info { get; } = new("test-tone", format.SampleRate, format.Channels);

    public long? Length { get; } = length;

    public bool CanSeek { get; } = canSeek;

    public long Frame => _frame;

    public static float Sample(long frame, double frequency, int sampleRate) =>
        (float)(0.5 * Math.Sin(2 * Math.PI * frequency * frame / sampleRate));

    public int Read(Span<float> destination)
    {
        var frames = destination.Length / format.Channels;
        if (Length is { } length)
            frames = (int)Math.Min(frames, Math.Max(0, length - _frame));

        for (var i = 0; i < frames; i++)
            destination.Slice(i * format.Channels, format.Channels).Fill(Sample(_frame + i, frequency, format.SampleRate));

        _frame += frames;
        return frames;
    }

    public void Seek(long frame)
    {
        if (!CanSeek)
            throw new NotSupportedException();

        _frame = frame;
    }

    public void Dispose() => Disposed = true;
}
