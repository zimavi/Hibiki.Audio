namespace Hibiki.Audio.Backends;

/// <summary>An output device as the audio system names it.</summary>
/// <param name="Id">Stays the same for the same device across runs, to save the choice by. Empty means the system default.</param>
public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

/// <summary>What a device calls on its audio thread to get audio. Must not throw, block or allocate.</summary>
public interface IAudioRenderer
{
    /// <summary>Fills <paramref name="output"/> with interleaved frames in the format the device was opened with.</summary>
    void Render(Span<float> output);
}

/// <summary>An audio system: finds output devices and opens them.</summary>
public interface IAudioOutputBackend : IDisposable
{
    /// <summary>
    /// The devices connected now. The system default is one of them, marked as such. May be called from any thread.
    /// </summary>
    IReadOnlyList<AudioDeviceInfo> GetDevices();

    /// <summary>
    /// Opens a device, stopped. The renderer is called on the device's thread once it is started. Called while another
    /// device is still open and running, when the engine switches; only one of them is ever started at a time.
    /// </summary>
    /// <param name="deviceId">An id from <see cref="GetDevices"/>; null or empty for the system default.</param>
    /// <param name="format">What the renderer produces. The audio system converts it to what the device wants.</param>
    /// <param name="periodFrames">The preferred callback size. The system may call with other sizes.</param>
    /// <exception cref="AudioBackendException">The device cannot be opened.</exception>
    IAudioOutputDevice Open(string? deviceId, AudioFormat format, int periodFrames, IAudioRenderer renderer);
}

public enum AudioDeviceNotification
{
    /// <summary>The device stopped without being asked to: unplugged, or its audio system went away.</summary>
    Lost = 1,

    /// <summary>The system moved the stream to another device (the default changed). Playback goes on.</summary>
    Rerouted = 2,
}

public sealed class AudioDeviceNotificationEventArgs(AudioDeviceNotification kind) : EventArgs
{
    public AudioDeviceNotification Kind { get; } = kind;
}

/// <summary>Counters kept since the device was opened.</summary>
/// <param name="LateCallbacks">Callbacks that came after the whole device buffer had run out.</param>
/// <param name="LongestGap">The longest time between the starts of two callbacks.</param>
/// <param name="LongestCallback">The longest time the renderer took.</param>
/// <param name="BufferDuration">How much audio the device buffer holds.</param>
public readonly record struct AudioOutputStats(
    long Callbacks,
    long Frames,
    long LateCallbacks,
    TimeSpan LongestGap,
    TimeSpan LongestCallback,
    TimeSpan BufferDuration);

/// <summary>
/// An open output device. Once started it calls the renderer continuously: the engine takes one that stops doing so for
/// lost and replaces it, whether or not it says anything. Dispose stops it and returns once no callback is running; it
/// must not be called from the renderer or from a notification.
/// </summary>
public interface IAudioOutputDevice : IDisposable
{
    /// <summary>The audio system, such as "WASAPI".</summary>
    string AudioSystem { get; }

    /// <summary>The device audio goes to now, which changes if the system moves the stream.</summary>
    string Name { get; }

    /// <summary>What the device itself runs at, which may differ from what the renderer produces.</summary>
    AudioFormat DeviceFormat { get; }

    int PeriodFrames { get; }

    int Periods { get; }

    /// <summary>
    /// Roughly how long audio handed to the renderer takes to be heard, in frames of the renderer's format: the whole
    /// device buffer. An estimate; the system may add more.
    /// </summary>
    int LatencyFrames { get; }

    /// <summary>Raised on an audio system thread. Must not block or call back into the device.</summary>
    event EventHandler<AudioDeviceNotificationEventArgs>? Notified;

    void Start();

    /// <summary>Returns once the renderer is no longer called.</summary>
    void Stop();

    AudioOutputStats GetStats();
}
