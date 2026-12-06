namespace Hibiki.Audio.Backends;

/// <summary>A backend could not do what was asked: its native library is missing, or a device cannot be opened.</summary>
public sealed class AudioBackendException : Exception
{
    public AudioBackendException(string message)
        : base(message)
    {
    }

    public AudioBackendException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
