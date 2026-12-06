using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Analysis;

/// <summary>
/// Carries blocks from the audio thread to one analysis thread without locks or allocations. Register
/// <see cref="Write"/> as a tap and poll <see cref="TryRead"/>. When the reader falls behind, new blocks are dropped
/// and counted; the audio thread never waits.
/// </summary>
/// <remarks>One writing thread (any number of taps of one engine) and one reading thread.</remarks>
public sealed class AudioTapBuffer
{
    private readonly float[] _samples;
    private readonly AudioProcessingContext[] _contexts;
    private readonly int[] _lengths;
    private readonly int _slotSize;
    private long _written;
    private long _read;
    private long _dropped;

    /// <param name="maximumBlockSize">The most frames a block has: the engine's buffer size.</param>
    /// <param name="capacity">How many blocks can wait for the reader.</param>
    public AudioTapBuffer(AudioFormat format, int maximumBlockSize, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.Channels, nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBlockSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        _slotSize = checked(maximumBlockSize * format.Channels);
        _samples = new float[checked(_slotSize * capacity)];
        _contexts = new AudioProcessingContext[capacity];
        _lengths = new int[capacity];
    }

    /// <summary>The length a buffer passed to <see cref="TryRead"/> never needs to exceed.</summary>
    public int MaximumSamples => _slotSize;

    public long DroppedBlocks => Interlocked.Read(ref _dropped);

    /// <summary>The tap. Throws for a block larger than the buffer was made for.</summary>
    public void Write(ReadOnlySpan<float> samples, in AudioProcessingContext context)
    {
        if (samples.Length > _slotSize)
            throw new ArgumentException("The block is larger than this buffer was made for.", nameof(samples));

        var written = _written;
        if (written - Volatile.Read(ref _read) == _contexts.Length)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        var slot = (int)(written % _contexts.Length);
        samples.CopyTo(_samples.AsSpan(slot * _slotSize));
        _lengths[slot] = samples.Length;
        _contexts[slot] = context;
        Volatile.Write(ref _written, written + 1);
    }

    /// <summary>Takes the oldest waiting block.</summary>
    /// <param name="sampleCount">How much of <paramref name="destination"/> was filled.</param>
    /// <returns>False when nothing is waiting.</returns>
    public bool TryRead(Span<float> destination, out int sampleCount, out AudioProcessingContext context)
    {
        var read = _read;
        if (read == Volatile.Read(ref _written))
        {
            sampleCount = 0;
            context = default;
            return false;
        }

        var slot = (int)(read % _contexts.Length);
        sampleCount = _lengths[slot];
        if (destination.Length < sampleCount)
            throw new ArgumentException("The destination is smaller than the block.", nameof(destination));

        _samples.AsSpan(slot * _slotSize, sampleCount).CopyTo(destination);
        context = _contexts[slot];
        Volatile.Write(ref _read, read + 1);
        return true;
    }
}
