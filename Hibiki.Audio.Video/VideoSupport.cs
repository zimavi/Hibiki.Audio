namespace Hibiki.Audio.Video;

public static class VideoSupport
{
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
