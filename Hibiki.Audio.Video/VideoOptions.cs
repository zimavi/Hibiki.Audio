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
    /// Asks for decoding by the graphics hardware: Direct3D 11 on Windows and VideoToolbox on macOS, for VP9 and AV1, and
    /// nothing on Linux. Where it cannot be had, or fails on the first picture, the processor decodes and <see cref="VideoInfo.UsesHardware"/>
    /// says so. Pictures are copied back to memory, so it saves processor time and not memory bandwidth. A stream that cannot
    /// seek is always decoded by the processor.
    /// </summary>
    public bool HardwareDecoding { get; init; }

    /// <summary>
    /// Also shows H.264 and HEVC, with the operating system's own decoders, where it has them (see
    /// <see cref="VideoSupport.DecoderFor"/>): Windows and macOS. <see cref="HardwareDecoding"/> does not apply to them:
    /// Windows's run on the processor, and macOS chooses for itself.
    /// </summary>
    public bool SystemCodecs { get; init; }

    /// <summary>How many decoded pictures wait for the clock. Each takes Width * Height * 4 bytes.</summary>
    public int QueueLength { get; init; } = 6;
}
