using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Hibiki.Audio.FFmpeg.Interop;

namespace Hibiki.Audio.FFmpeg;

/// <summary>A managed stream as the native decoder reads it. Nothing it throws crosses into native code.</summary>
internal sealed unsafe class StreamInput
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly long _start;
    private GCHandle _self;

    public StreamInput(Stream stream, bool leaveOpen)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _start = stream.CanSeek ? stream.Position : 0;
        _self = GCHandle.Alloc(this);
    }

    /// <summary>The last thing the stream threw.</summary>
    public Exception? Failure { get; private set; }

    public NativeStream Describe() => new()
    {
        Opaque = GCHandle.ToIntPtr(_self),
        Read = &OnRead,
        Seek = _stream.CanSeek ? &OnSeek : null,
        Length = _stream.CanSeek ? _stream.Length - _start : -1,
    };

    /// <summary>Lets go of the stream without disposing it. The native decoder must be closed.</summary>
    public void Release()
    {
        if (_self.IsAllocated)
            _self.Free();
    }

    /// <summary>As <see cref="Release"/>, and disposes the stream unless it is to be left open.</summary>
    public void Close()
    {
        if (!_self.IsAllocated)
            return;

        _self.Free();
        if (!_leaveOpen)
            _stream.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnRead(nint opaque, byte* buffer, int capacity)
    {
        var input = (StreamInput)GCHandle.FromIntPtr(opaque).Target!;
        try
        {
            return input._stream.Read(new Span<byte>(buffer, capacity));
        }
        catch (Exception exception)
        {
            input.Failure = exception;
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnSeek(nint opaque, long position)
    {
        var input = (StreamInput)GCHandle.FromIntPtr(opaque).Target!;
        try
        {
            input._stream.Position = input._start + position;
            return 0;
        }
        catch (Exception exception)
        {
            input.Failure = exception;
            return -1;
        }
    }
}
