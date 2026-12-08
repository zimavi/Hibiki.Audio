namespace Hibiki.Audio.Buffering;

/// <summary>
/// Preallocated queue of interleaved frames between one writing thread and one reading thread, without locks or
/// allocations. Neither side waits: a call moves what fits and says how many frames that was.
/// </summary>
/// <remarks>
/// Positions count frames since the buffer was made. The reading position never goes back; the writing position only
/// does when the writer takes back frames with <see cref="Rewind"/>.
/// </remarks>
internal sealed class PcmRingBuffer
{
    private readonly float[] _samples;
    private readonly int _channels;
    private long _written;
    private long _read;
    private long _hold = long.MaxValue;

    public PcmRingBuffer(int channels, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        _channels = channels;
        _samples = new float[checked(channels * capacity)];
        Capacity = capacity;
    }

    /// <summary>In frames.</summary>
    public int Capacity { get; }

    /// <summary>The position the next written frame gets.</summary>
    public long WritePosition => Volatile.Read(ref _written);

    /// <summary>The position of the next frame to be read.</summary>
    public long ReadPosition => Volatile.Read(ref _read);

    /// <summary>Writing side: how many frames fit now. The reader can only make this grow.</summary>
    public int FreeFrames => Capacity - (int)(_written - Volatile.Read(ref _read));

    /// <summary>Reading side: how many frames wait now. Only <see cref="Hold"/> makes this shrink.</summary>
    public int AvailableFrames
    {
        get
        {
            // The hold first: a reader that finds it lifted also finds the position the writer went back to.
            var hold = Volatile.Read(ref _hold);
            return (int)Math.Max(0, Math.Min(hold, Volatile.Read(ref _written)) - _read);
        }
    }

    /// <summary>
    /// Writing side. Keeps the reader from going past <paramref name="position"/> until <see cref="Release"/>. A read
    /// already running may not have seen it: wait that out before looking at <see cref="ReadPosition"/>.
    /// </summary>
    public void Hold(long position) => Interlocked.Exchange(ref _hold, position);

    public void Release() => Interlocked.Exchange(ref _hold, long.MaxValue);

    /// <summary>
    /// Writing side, while held: forgets the frames from <paramref name="position"/> on, none of which may have been
    /// read, so that others can be written in their place.
    /// </summary>
    public void Rewind(long position)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, ReadPosition);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(position, _written);
        Volatile.Write(ref _written, position);
    }

    /// <summary>Writing side. Takes as many whole frames as fit.</summary>
    /// <returns>Frames taken.</returns>
    public int Write(ReadOnlySpan<float> samples)
    {
        var frames = Math.Min(Frames(samples.Length), FreeFrames);
        var (offset, first) = Region(_written, frames);
        samples[..first].CopyTo(_samples.AsSpan(offset));
        samples[first..(frames * _channels)].CopyTo(_samples);
        Volatile.Write(ref _written, _written + frames);
        return frames;
    }

    /// <summary>Reading side. Fills as many whole frames as are waiting and leaves the rest of the span alone.</summary>
    /// <returns>Frames filled.</returns>
    public int Read(Span<float> destination)
    {
        var frames = Math.Min(Frames(destination.Length), AvailableFrames);
        var (offset, first) = Region(_read, frames);
        _samples.AsSpan(offset, first).CopyTo(destination);
        _samples.AsSpan(0, frames * _channels - first).CopyTo(destination[first..]);
        Volatile.Write(ref _read, _read + frames);
        return frames;
    }

    /// <summary>
    /// Reading side. Discards frames before <paramref name="position"/>, as far as they have been written. A position
    /// already passed does nothing.
    /// </summary>
    public void SkipTo(long position) =>
        Volatile.Write(ref _read, Math.Clamp(position, _read, Volatile.Read(ref _written)));

    private int Frames(int sampleCount) =>
        sampleCount % _channels == 0
            ? sampleCount / _channels
            : throw new ArgumentException("The span does not hold whole frames.");

    /// <summary>Where a run of frames starts in the array, and how many samples fit before it wraps.</summary>
    private (int Offset, int First) Region(long position, int frames)
    {
        var offset = (int)(position % Capacity) * _channels;
        return (offset, Math.Min(frames * _channels, _samples.Length - offset));
    }
}
