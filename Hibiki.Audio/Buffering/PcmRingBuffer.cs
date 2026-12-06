using System.Runtime.InteropServices;

namespace Hibiki.Audio.Buffering;

/// <summary>Where a buffer keeps its samples.</summary>
internal enum SampleStorage
{
    /// <summary>A <c>float[]</c> on the managed heap (a large one lands on the large object heap).</summary>
    Managed = 0,

    /// <summary>Unmanaged memory from <see cref="NativeMemory"/>: outside the garbage collector's heap, never moved.</summary>
    Native = 1,
}

/// <summary>
/// Preallocated queue of interleaved frames between one writing thread and one reading thread, without locks or
/// allocations. Neither side waits: a call moves what fits and says how many frames that was.
/// </summary>
/// <remarks>
/// Positions count frames since the buffer was made and never go back. Native storage is released by
/// <see cref="Dispose"/>, which must not run while either thread may still be inside a call: the owner stops the
/// writer and the reader first (the engine disposes the device, then the decoder worker, then the ring). After it,
/// <see cref="Write"/>, <see cref="Read"/> and <see cref="SkipTo"/> throw <see cref="ObjectDisposedException"/> for
/// either storage. A buffer that is not disposed frees its native memory when it is collected.
/// </remarks>
internal sealed unsafe class PcmRingBuffer : IDisposable
{
    private readonly float[]? _managed;
    private readonly int _length;
    private readonly int _channels;
    private float* _native;
    private volatile bool _disposed;
    private long _written;
    private long _read;

    /// <exception cref="OutOfMemoryException">Native storage could not be allocated; nothing is held.</exception>
    public PcmRingBuffer(int channels, int capacity, SampleStorage storage = SampleStorage.Managed)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        if (!Enum.IsDefined(storage))
            throw new ArgumentOutOfRangeException(nameof(storage));

        _channels = channels;
        _length = checked(channels * capacity);
        Capacity = capacity;
        Storage = storage;

        if (storage == SampleStorage.Managed)
        {
            _managed = new float[_length];
            GC.SuppressFinalize(this); // only native memory needs the finalizer
        }
        else
        {
            _native = (float*)NativeMemory.AllocZeroed(checked((nuint)_length * sizeof(float)));
        }
    }

    ~PcmRingBuffer() => Free();

    public SampleStorage Storage { get; }

    /// <summary>In frames.</summary>
    public int Capacity { get; }

    /// <summary>The position the next written frame gets.</summary>
    public long WritePosition => Volatile.Read(ref _written);

    /// <summary>The position of the next frame to be read.</summary>
    public long ReadPosition => Volatile.Read(ref _read);

    /// <summary>Writing side: how many frames fit now. The reader can only make this grow.</summary>
    public int FreeFrames => Capacity - (int)(_written - Volatile.Read(ref _read));

    /// <summary>Reading side: how many frames wait now. The writer can only make this grow.</summary>
    public int AvailableFrames => (int)(Volatile.Read(ref _written) - _read);

    /// <summary>Writing side. Takes as many whole frames as fit.</summary>
    /// <returns>Frames taken.</returns>
    public int Write(ReadOnlySpan<float> samples)
    {
        var storage = Samples();
        var frames = Math.Min(Frames(samples.Length), FreeFrames);
        var (offset, first) = Region(_written, frames);
        samples[..first].CopyTo(storage[offset..]);
        samples[first..(frames * _channels)].CopyTo(storage);
        Volatile.Write(ref _written, _written + frames);
        return frames;
    }

    /// <summary>Reading side. Fills as many whole frames as are waiting and leaves the rest of the span alone.</summary>
    /// <returns>Frames filled.</returns>
    public int Read(Span<float> destination)
    {
        var storage = Samples();
        var frames = Math.Min(Frames(destination.Length), AvailableFrames);
        var (offset, first) = Region(_read, frames);
        storage.Slice(offset, first).CopyTo(destination);
        storage[..(frames * _channels - first)].CopyTo(destination[first..]);
        Volatile.Write(ref _read, _read + frames);
        return frames;
    }

    /// <summary>
    /// Reading side. Discards frames before <paramref name="position"/>, as far as they have been written. A position
    /// already passed does nothing.
    /// </summary>
    public void SkipTo(long position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Volatile.Write(ref _read, Math.Clamp(position, _read, Volatile.Read(ref _written)));
    }

    /// <summary>Releases native storage. Safe to call twice. See the remarks on the type for when.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Free();
        GC.SuppressFinalize(this);
    }

    private void Free()
    {
        var native = _native;
        _native = null;
        if (native is not null)
            NativeMemory.Free(native);
    }

    private Span<float> Samples()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _managed ?? new Span<float>(_native, _length);
    }

    private int Frames(int sampleCount) =>
        sampleCount % _channels == 0
            ? sampleCount / _channels
            : throw new ArgumentException("The span does not hold whole frames.");

    /// <summary>Where a run of frames starts in the array, and how many samples fit before it wraps.</summary>
    private (int Offset, int First) Region(long position, int frames)
    {
        var offset = (int)(position % Capacity) * _channels;
        return (offset, Math.Min(frames * _channels, _length - offset));
    }
}
