using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hibiki.Audio.Miniaudio.Interop;

/// <summary>The C interface of <c>hibiki_miniaudio</c> (Hibiki.Audio.Native/shim/hibiki_miniaudio.h), nothing more.</summary>
internal static unsafe partial class NativeMethods
{
    public const string Library = "hibiki_miniaudio";

    /// <summary>Must equal HBK_MA_ABI_VERSION in the header.</summary>
    public const int AbiVersion = 1;

    public const int IdCapacity = 640;
    public const int NameCapacity = 256;

    [LibraryImport(Library, EntryPoint = "hbk_ma_abi_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetAbiVersion();

    [LibraryImport(Library, EntryPoint = "hbk_ma_miniaudio_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint GetMiniaudioVersion();

    [LibraryImport(Library, EntryPoint = "hbk_ma_error_string")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint GetErrorString(int result);

    [LibraryImport(Library, EntryPoint = "hbk_ma_context_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int CreateContext(int useNullBackend, out ContextHandle context);

    [LibraryImport(Library, EntryPoint = "hbk_ma_context_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void DestroyContext(nint context);

    [LibraryImport(Library, EntryPoint = "hbk_ma_enumerate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int Enumerate(ContextHandle context, DeviceEntry* entries, int capacity, out int count);

    [LibraryImport(Library, EntryPoint = "hbk_ma_device_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int CreateDevice(ContextHandle context, in DeviceConfig config, out DeviceHandle device);

    [LibraryImport(Library, EntryPoint = "hbk_ma_device_start")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int StartDevice(DeviceHandle device);

    [LibraryImport(Library, EntryPoint = "hbk_ma_device_stop")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int StopDevice(DeviceHandle device);

    [LibraryImport(Library, EntryPoint = "hbk_ma_device_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void DestroyDevice(nint device);

    [LibraryImport(Library, EntryPoint = "hbk_ma_device_get_info")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetDeviceInfo(DeviceHandle device, out DeviceInfo info);

    [LibraryImport(Library, EntryPoint = "hbk_ma_device_get_stats")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void GetDeviceStats(DeviceHandle device, out DeviceStats stats);

    public static string ErrorMessage(int result) =>
        Marshal.PtrToStringUTF8(GetErrorString(result)) ?? $"error {result}";

    public static string MiniaudioVersion() => Marshal.PtrToStringUTF8(GetMiniaudioVersion()) ?? "?";
}

/// <summary>hbk_ma_device_entry</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DeviceEntry
{
    public fixed byte Id[NativeMethods.IdCapacity];
    public fixed byte Name[NativeMethods.NameCapacity];
    public int IsDefault;
}

/// <summary>hbk_ma_device_config</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DeviceConfig
{
    public byte* DeviceId;
    public uint SampleRate;
    public uint Channels;
    public uint PeriodFrames;
    public uint Periods;
    public delegate* unmanaged[Cdecl]<void*, float*, uint, void> DataCallback;
    public delegate* unmanaged[Cdecl]<void*, int, void> NotifyCallback;
    public void* User;
}

/// <summary>hbk_ma_device_info</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DeviceInfo
{
    public fixed byte Backend[32];
    public fixed byte Name[NativeMethods.NameCapacity];
    public uint SampleRate;
    public uint Channels;
    public uint PeriodFrames;
    public uint Periods;
}

/// <summary>hbk_ma_device_stats</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DeviceStats
{
    public ulong Callbacks;
    public ulong Frames;
    public ulong LateCallbacks;
    public ulong MaxGapNs;
    public ulong MaxCallbackNs;
    public ulong BufferNs;
}

internal sealed class ContextHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public ContextHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle()
    {
        NativeMethods.DestroyContext(handle);
        return true;
    }
}

internal sealed class DeviceHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public DeviceHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle()
    {
        NativeMethods.DestroyDevice(handle);
        return true;
    }
}
