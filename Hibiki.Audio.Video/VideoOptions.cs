namespace Hibiki.Audio.Video;

public sealed class VideoOptions
{
    /// <summary>
    /// Pictures are reduced, never enlarged and keeping their shape, to fit inside this box; 0 leaves that side alone.
    /// A 4K picture is some 33 MB, so a player showing a small window gains a lot by setting these.
    /// </summary>
    public int MaxWidth { get; init; }

    public int MaxHeight { get; init; }

    /// <summary>How many decoded pictures wait for the clock. Each takes Width * Height * 4 bytes.</summary>
    public int QueueLength { get; init; } = 6;
}
