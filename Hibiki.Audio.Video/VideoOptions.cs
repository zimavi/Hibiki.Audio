namespace Hibiki.Audio.Video;

public sealed class VideoOptions
{
    /// <summary>
    /// Pictures are reduced, never enlarged and keeping their shape, to fit inside this box; 0 leaves that side alone.
    /// A 4K picture is some 33 MB, so a player showing a small window gains a lot by setting these.
    /// </summary>
    public int MaxWidth { get; init; }

    public int MaxHeight { get; init; }

    /// <summary>
    /// Asks for decoding by the graphics hardware: Direct3D 11 on Windows and VideoToolbox on macOS, for VP9 and AV1. With a
    /// user's FFmpeg also for H.264 and HEVC, where it was built with it: Direct3D 11 on Windows, VAAPI or else NVDEC on
    /// Linux (the installed FFmpeg that <see cref="SystemCodecs"/> uses there included). Where it cannot be had, or fails on the first picture, the processor decodes and <see cref="VideoInfo.UsesHardware"/>
    /// says so. Pictures are copied back to memory, so it saves processor time and not memory bandwidth. A stream that cannot
    /// seek is always decoded by the processor.
    /// </summary>
    public bool HardwareDecoding { get; init; }

    /// <summary>
    /// Also shows H.264 and HEVC with what the system has (see <see cref="VideoSupport.DecoderFor(string, VideoOptions)"/>):
    /// the operating system's own decoders on Windows and macOS, the installed FFmpeg (6.1 to 9) on Linux.
    /// <see cref="HardwareDecoding"/> applies to Windows's decoders too. macOS's chooses for itself, whatever is asked, and
    /// <see cref="VideoInfo.UsesHardware"/> is false there.
    /// </summary>
    public bool SystemCodecs { get; init; }

    /// <summary>
    /// The full path of a folder with a user's FFmpeg libraries, used for H.264 and HEVC in place of the system's, whatever
    /// <see cref="SystemCodecs"/> says. Linux and Windows so far. One FFmpeg is loaded per process: see
    /// <see cref="VideoSupport.LoadExternalFFmpeg"/>. Loading libraries runs their code, so this must come from the person
    /// using the application and from nothing else.
    /// </summary>
    public string? FFmpegFolder { get; init; }

    /// <summary>How many decoded pictures wait for the clock. Each takes Width * Height * 4 bytes.</summary>
    public int QueueLength { get; init; } = 6;
}
