using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Hibiki.Audio.Stretch.Interop;

/// <summary>The C interface of <c>hibiki_stretch</c> (Hibiki.Audio.Native/shim/hibiki_stretch.h), nothing more.</summary>
internal static unsafe partial class NativeMethods
{
    public const string Library = "hibiki_stretch";

    /// <summary>Must equal HBK_ST_ABI_VERSION in the header.</summary>
    public const int AbiVersion = 1;

    [LibraryImport(Library, EntryPoint = "hbk_st_abi_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetAbiVersion();

    [LibraryImport(Library, EntryPoint = "hbk_st_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial StretcherHandle Create(int channels, int sampleRate);

    [LibraryImport(Library, EntryPoint = "hbk_st_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Destroy(nint stretcher);

    [LibraryImport(Library, EntryPoint = "hbk_st_lead")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int GetLead(StretcherHandle stretcher, double speed);

    [LibraryImport(Library, EntryPoint = "hbk_st_prime")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Prime(StretcherHandle stretcher, float* input, int frames, double pitch);

    [LibraryImport(Library, EntryPoint = "hbk_st_process")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void Process(
        StretcherHandle stretcher, float* input, int inputFrames, float* output, int outputFrames, double pitch);
}

internal sealed class StretcherHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle()
    {
        NativeMethods.Destroy(handle);
        return true;
    }
}
