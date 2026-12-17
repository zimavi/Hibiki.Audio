using Hibiki.Audio.Video.Interop;

namespace Hibiki.Audio.Video;

/// <summary>Who decodes a codec. The values are the native ones.</summary>
public enum VideoDecoderKind
{
    None,

    /// <summary>This package's own FFmpeg.</summary>
    Bundled,

    /// <summary>The operating system, when <see cref="VideoOptions.SystemCodecs"/> asks for it.</summary>
    System,
}

public static class VideoSupport
{
    /// <summary>
    /// Who can decode a codec, by FFmpeg's name for it, such as "vp9" or "hevc". A decoder that is there may still refuse a
    /// particular video.
    /// </summary>
    /// <exception cref="VideoException">The native library is missing or does not match.</exception>
    public static VideoDecoderKind DecoderFor(string codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        VideoNative.EnsureLoaded();
        return (VideoDecoderKind)NativeMethods.DecoderFor(codec);
    }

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
