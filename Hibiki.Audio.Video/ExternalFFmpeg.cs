using System.Runtime.InteropServices;
using Hibiki.Audio.Video.Interop;

namespace Hibiki.Audio.Video;

public enum ExternalFFmpegState
{
    /// <summary>Loaded, with a decoder for H.264 or HEVC.</summary>
    Loaded,

    /// <summary>No FFmpeg libraries there, or none of a version this package has a wrapper for.</summary>
    NotFound,

    /// <summary>FFmpeg is there, but it is older than 6.1.</summary>
    UnsupportedVersion,

    /// <summary>A library of it, or this package's wrapper for its version, could not be loaded.</summary>
    LoadFailed,

    /// <summary>It has neither an H.264 nor an HEVC decoder: its build left them out.</summary>
    NoDecoder,

    /// <summary>Another FFmpeg is in the process already, and cannot be taken out of it.</summary>
    RestartNeeded,
}

/// <param name="Version">FFmpeg's own version text, when it was loaded.</param>
public sealed record ExternalFFmpegStatus(ExternalFFmpegState State, string? Version = null);

/// <summary>
/// A user's FFmpeg, for the codecs Hibiki's own build leaves out. For each FFmpeg major this package has a wrapper
/// (hibiki_video_av&lt;avcodec major&gt;), built against that major's headers and linked to the ordinary library names. The
/// system's loader binds them, after the libraries of a picked folder have been loaded first by their full paths.
/// Linux and Windows have these wrappers; macOS has VideoToolbox and none yet. The system's own FFmpeg is only looked for
/// on Linux: Windows has none.
/// </summary>
internal static unsafe class ExternalFFmpeg
{
    // libavcodec's major, newest first. 6.1 is 60.31; 6.0 shares the number and lacks what the wrapper uses.
    private const int NewestMajor = 63;
    private const int OldestMajor = 60;
    private const int OldestMinorOfOldest = 31;

    private static readonly Lock Gate = new();
    private static bool _loaded; // a library is in the process: what is there stays
    private static string? _folder;
    private static ExternalFFmpegStatus _status = new(ExternalFFmpegState.NotFound);
    private static VideoApi? _api;

    /// <summary>The wrapper that the options ask for, loading it; null when they ask for none or it does not work.</summary>
    public static VideoApi? For(VideoOptions options)
    {
        var folder = options.FFmpegFolder;
        if (folder is null && !(options.SystemCodecs && OperatingSystem.IsLinux()))
            return null;

        lock (Gate)
        {
            return LoadLocked(folder).State == ExternalFFmpegState.Loaded ? _api : null;
        }
    }

    public static ExternalFFmpegStatus Load(string? folder)
    {
        lock (Gate)
        {
            return LoadLocked(folder);
        }
    }

    private static ExternalFFmpegStatus LoadLocked(string? folder)
    {
        if (_loaded)
            return folder == _folder ? _status : new ExternalFFmpegStatus(ExternalFFmpegState.RestartNeeded);

        var possible = folder is null ? OperatingSystem.IsLinux() : OperatingSystem.IsLinux() || OperatingSystem.IsWindows();
        if (!possible || (folder is not null && !Path.IsPathFullyQualified(folder)))
            return new ExternalFFmpegStatus(ExternalFFmpegState.NotFound);

        var status = Attempt(folder, out var api);
        if (_loaded)
            (_folder, _status, _api) = (folder, status, api);

        return status;
    }

    // Sets _loaded as soon as a library is in the process. A folder's libraries are loaded by full path and in the order they
    // need each other: the loader finds them there when the next one, or the wrapper, asks for them by name.
    private static ExternalFFmpegStatus Attempt(string? folder, out VideoApi? api)
    {
        api = null;
        for (var major = NewestMajor; major >= OldestMajor; major--)
        {
            // The numbers of the others of one FFmpeg: avcodec 60 is with avutil 58, swresample 4 and swscale 7.
            nint avcodec;
            if (folder is null)
            {
                // The system's own loader finds what each needs.
                if (!TryOpen("avcodec", major, null, out avcodec))
                    continue;

                _loaded = true;
            }
            else
            {
                if (!File.Exists(Path.Combine(folder, Name("avcodec", major))))
                    continue;

                _loaded = true;
                if (!TryOpen("avutil", major - 2, folder, out _))
                    return new ExternalFFmpegStatus(ExternalFFmpegState.LoadFailed);

                TryOpen("swresample", major - 54, folder, out _); // not every build has it
                if (!TryOpen("avcodec", major, folder, out avcodec))
                    return new ExternalFFmpegStatus(ExternalFFmpegState.LoadFailed);
            }

            var version = ((delegate* unmanaged[Cdecl]<uint>)NativeLibrary.GetExport(avcodec, "avcodec_version"))();
            if (version >> 16 != major || (major == OldestMajor && ((version >> 8) & 0xFF) < OldestMinorOfOldest))
                return new ExternalFFmpegStatus(ExternalFFmpegState.UnsupportedVersion);

            if (!TryOpen("avformat", major, folder, out _) || !TryOpen("swscale", major - 53, folder, out _)
                || !TryOpen("avutil", major - 2, folder, out _))
                return new ExternalFFmpegStatus(ExternalFFmpegState.LoadFailed);

            try
            {
                api = VideoApi.Load($"hibiki_video_av{major}");
            }
            catch (VideoException)
            {
                return new ExternalFFmpegStatus(ExternalFFmpegState.LoadFailed);
            }

            if (api.DecoderFor("h264") == 0 && api.DecoderFor("hevc") == 0)
            {
                api = null;
                return new ExternalFFmpegStatus(ExternalFFmpegState.NoDecoder);
            }

            return new ExternalFFmpegStatus(ExternalFFmpegState.Loaded, api.Version);
        }

        return new ExternalFFmpegStatus(ExternalFFmpegState.NotFound);
    }

    private static string Name(string library, int major)
        => OperatingSystem.IsWindows() ? $"{library}-{major}.dll" : $"lib{library}.so.{major}";

    private static bool TryOpen(string library, int major, string? folder, out nint handle)
    {
        var name = Name(library, major);
        handle = 0;
        return folder is null
            ? NativeLibrary.TryLoad(name, out handle)
            : File.Exists(Path.Combine(folder, name)) && NativeLibrary.TryLoad(Path.Combine(folder, name), out handle);
    }
}
