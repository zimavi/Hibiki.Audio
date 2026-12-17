using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hibiki.Audio.FFmpeg.Interop;

/// <summary>The C interface of <c>hibiki_ffmpeg</c> (Hibiki.Audio.Native/shim/hibiki_ffmpeg.h), nothing more.</summary>
internal static unsafe partial class NativeMethods
{
    public const string Library = "hibiki_ffmpeg";

    /// <summary>Must equal HBK_FF_ABI_VERSION in the header.</summary>
    public const int AbiVersion = 4;

    public const int CodecCapacity = 32;

    // The wrapper is looked for where the package and the build script put it; the FFmpeg libraries beside it are then
    // found by the system's loader. Anything else is left to the runtime's own probing.
    static NativeMethods() => NativeLibrary.SetDllImportResolver(typeof(NativeMethods).Assembly, static (name, _, _) =>
    {
        var file = OperatingSystem.IsWindows() ? "hibiki_ffmpeg.dll"
            : OperatingSystem.IsMacOS() ? "libhibiki_ffmpeg.dylib"
            : "libhibiki_ffmpeg.so";
        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeFolder, "native", file);
        return name == Library && File.Exists(path) && NativeLibrary.TryLoad(path, out var handle) ? handle : 0;
    });

    /// <summary>The folder name used under <c>runtimes</c>, such as win-x64.</summary>
    public static string RuntimeFolder =>
        $"{(OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")}-"
        + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    [LibraryImport(Library, EntryPoint = "hbk_ff_abi_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetAbiVersion();

    [LibraryImport(Library, EntryPoint = "hbk_ff_error_string")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void GetErrorString(int result, byte* buffer, int capacity);

    [LibraryImport(Library, EntryPoint = "hbk_ff_has_decoder", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int HasDecoder(string codec);

    [LibraryImport(Library, EntryPoint = "hbk_ff_open_file", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int OpenFile(string path, int sampleRate, int channels, int* cancel, out DecoderHandle decoder);

    [LibraryImport(Library, EntryPoint = "hbk_ff_open_stream")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int OpenStream(NativeStream* stream, int sampleRate, int channels, int* cancel, out DecoderHandle decoder);

    [LibraryImport(Library, EntryPoint = "hbk_ff_get_info")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void GetInfo(DecoderHandle decoder, out NativeInfo info);

    [LibraryImport(Library, EntryPoint = "hbk_ff_read")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Read(DecoderHandle decoder, float* output, int frames, out int read);

    [LibraryImport(Library, EntryPoint = "hbk_ff_seek")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Seek(DecoderHandle decoder, long frame);

    [LibraryImport(Library, EntryPoint = "hbk_ff_close")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Close(nint decoder);

    public static string ErrorMessage(int result)
    {
        var buffer = stackalloc byte[128];
        GetErrorString(result, buffer, 128);
        return Marshal.PtrToStringUTF8((nint)buffer) is { Length: > 0 } text ? text : "unknown error";
    }
}

/// <summary>hbk_ff_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeInfo
{
    public fixed byte Codec[NativeMethods.CodecCapacity];
    public int SampleRate;
    public int Channels;
    public int BitsPerSample;
    public int CanSeek;
    public long BitRate;
    public long Length;
}

/// <summary>hbk_ff_stream</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeStream
{
    public nint Opaque;
    public delegate* unmanaged[Cdecl]<nint, byte*, int, int> Read;
    public delegate* unmanaged[Cdecl]<nint, long, int> Seek;
    public long Length;
}

internal sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public DecoderHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle()
    {
        NativeMethods.Close(handle);
        return true;
    }
}
