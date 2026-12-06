using System.Reflection;
using System.Runtime.InteropServices;

namespace Hibiki.Audio.Miniaudio.Interop;

/// <summary>
/// Finds <c>hibiki_miniaudio</c> in <c>runtimes/&lt;rid&gt;/native</c> next to the application, the shape the NuGet
/// package has and the build script produces. Anything it does not find is left to the runtime's own
/// probing (the application folder and the dependency file).
/// </summary>
internal static class NativeLibraryResolver
{
    private static readonly Lock Gate = new();
    private static bool _registered;

    public static void EnsureRegistered()
    {
        lock (Gate)
        {
            if (_registered)
                return;

            NativeLibrary.SetDllImportResolver(typeof(NativeLibraryResolver).Assembly, Resolve);
            _registered = true;
        }
    }

    /// <summary>The folder name used under <c>runtimes</c>, such as win-x64 or linux-arm64.</summary>
    internal static string RuntimeFolder()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            Architecture.Arm => "arm",
            var other => other.ToString().ToLowerInvariant(),
        };
        return $"{os}-{architecture}";
    }

    internal static string FileName() =>
        OperatingSystem.IsWindows() ? "hibiki_miniaudio.dll"
        : OperatingSystem.IsMacOS() ? "libhibiki_miniaudio.dylib"
        : "libhibiki_miniaudio.so";

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != NativeMethods.Library)
            return 0;

        var candidate = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeFolder(), "native", FileName());
        return File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle) ? handle : 0;
    }
}
