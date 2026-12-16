namespace Hibiki.Audio.Video;

/// <summary>What a source's video is, as found on opening.</summary>
/// <param name="Codec">FFmpeg's name for the codec, such as vp9 or av1.</param>
/// <param name="Width">Of the pictures the decoder delivers: the video's own size, or smaller when limited by <see cref="VideoOptions"/>.</param>
/// <param name="SourceWidth">The video's own.</param>
/// <param name="PixelAspect">The shape of one pixel, width over height; 1 when square or unknown. Show the picture Width * PixelAspect wide for Height.</param>
/// <param name="FrameRate">The average in frames per second; 0 when unknown.</param>
/// <param name="Duration">What the container says, which can be an estimate; null when unknown.</param>
/// <param name="BitRate">Of the whole source in bits per second; 0 when unknown.</param>
/// <param name="UsesHardware">Whether the graphics hardware decodes it: only when asked for in <see cref="VideoOptions" /> and the machine, the codec and the picture allow; never for <see cref="VideoProbe" />.</param>
public sealed record VideoInfo(
    string Codec,
    int Width,
    int Height,
    int SourceWidth,
    int SourceHeight,
    double PixelAspect,
    double FrameRate,
    TimeSpan? Duration,
    bool CanSeek,
    long BitRate,
    bool UsesHardware);
