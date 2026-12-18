using Hibiki.Audio.Video.Interop;

namespace Hibiki.Audio.Video;

/// <summary>Who decodes a codec. The values are the native ones.</summary>
public enum VideoDecoderKind
{
    None,

    /// <summary>This package's own FFmpeg.</summary>
    Bundled,

    /// <summary>
    /// The operating system, when <see cref="VideoOptions.SystemCodecs"/> asks for it; on Linux, its installed FFmpeg.
    /// </summary>
    System,

    /// <summary>The FFmpeg of <see cref="VideoOptions.FFmpegFolder"/>.</summary>
    External,
}

public static class VideoSupport
{
    /// <summary>
    /// Who can decode a codec, by FFmpeg's name for it, such as "vp9" or "hevc". A decoder that is there may still refuse a
    /// particular video.
    /// </summary>
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    public static VideoDecoderKind DecoderFor(string codec) => DecoderFor(codec, new VideoOptions { SystemCodecs = true });

    /// <summary>
    /// As <see cref="DecoderFor(string)"/>, for what the options ask for: a <see cref="VideoOptions.FFmpegFolder"/> stands in
    /// place of the system's codecs.
    /// </summary>
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    public static VideoDecoderKind DecoderFor(string codec, VideoOptions options)
    {
        ArgumentNullException.ThrowIfNull(codec);
        ArgumentNullException.ThrowIfNull(options);
        var own = (VideoDecoderKind)VideoApi.Bundled.DecoderFor(codec);
        if (own == VideoDecoderKind.Bundled || (own == VideoDecoderKind.System && options.FFmpegFolder is null))
            return own;

        if (ExternalFFmpeg.For(options) is not { } user || user.DecoderFor(codec) == 0)
            return VideoDecoderKind.None;

        return options.FFmpegFolder is null ? VideoDecoderKind.System : VideoDecoderKind.External;
    }

    /// <summary>
    /// Loads a user's FFmpeg and says how that went: the one in the folder, or with null the system's installed one (Linux;
    /// a folder also on Windows). Opening and probing load it by themselves; call this to learn why it does not work. Libraries that are in
    /// the process stay there, so a different folder after that needs a restart.
    /// </summary>
    public static ExternalFFmpegStatus LoadExternalFFmpeg(string? folder) => ExternalFFmpeg.Load(folder);

    /// <summary>Whether the native video library is present and matches, so that decoding can work at all.</summary>
    public static bool IsAvailable
    {
        get
        {
            try
            {
                VideoNative.EnsureLoaded();
                return true;
            }
            catch (VideoException)
            {
                return false;
            }
        }
    }
}
