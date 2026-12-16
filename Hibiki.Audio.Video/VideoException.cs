namespace Hibiki.Audio.Video;

/// <summary>The native video library is missing or does not match this package.</summary>
public sealed class VideoException(string message, Exception? inner = null) : Exception(message, inner);
