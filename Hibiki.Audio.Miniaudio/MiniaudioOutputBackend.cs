using System.Text;
using Hibiki.Audio.Backends;
using Hibiki.Audio.Miniaudio.Interop;

namespace Hibiki.Audio.Miniaudio;

/// <summary>
/// Output through miniaudio: WASAPI on Windows, PulseAudio or ALSA on Linux, CoreAudio on macOS. Needs the native
/// <c>hibiki_miniaudio</c> library, found under <c>runtimes/&lt;rid&gt;/native</c>.
/// </summary>
public sealed unsafe class MiniaudioOutputBackend : IAudioOutputBackend
{
    private readonly ContextHandle _context;
    private readonly Lock _enumeration = new(); // the list miniaudio returns is the context's, rewritten by the next call

    private MiniaudioOutputBackend(ContextHandle context) => _context = context;

    /// <summary>
    /// Periods in the device buffer, 6 unless set: with the engine's 512-frame periods at 48 kHz that is 64 ms. The
    /// managed audio code runs inside the device's callback, so a garbage collection that pauses it longer than the
    /// buffer holds is heard as a dropout; see the README. A provisional default, to be revisited once Hibiki runs
    /// under a real application's load.
    /// </summary>
    public const int DefaultPeriods = 6;

    private int _periods = DefaultPeriods;

    /// <summary>
    /// Periods in the device buffer of devices opened from now on; the buffer is this many times the period size given
    /// to <see cref="Open"/>. More periods survive longer pauses and add delay.
    /// </summary>
    public int Periods
    {
        get => _periods;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 2);
            _periods = value;
        }
    }

    /// <summary>Opens the platform's audio system.</summary>
    /// <exception cref="AudioBackendException">The native library is missing or does not match, or no audio system works.</exception>
    public static MiniaudioOutputBackend Create() => Create(useNullBackend: false);

    /// <summary>A device that plays to nowhere, in real time: for tests that have no sound hardware.</summary>
    internal static MiniaudioOutputBackend CreateNull() => Create(useNullBackend: true);

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        ObjectDisposedException.ThrowIf(_context.IsClosed, this);
        using var _ = _enumeration.EnterScope();

        // The count can change between asking and filling, so ask again with the room that was reported.
        var entries = new DeviceEntry[16];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            int count;
            fixed (DeviceEntry* first = entries)
            {
                Check(NativeMethods.Enumerate(_context, first, entries.Length, out count), "list the output devices");

                if (count <= entries.Length)
                {
                    var devices = new AudioDeviceInfo[count];
                    for (var i = 0; i < count; i++)
                        devices[i] = new AudioDeviceInfo(Text(first[i].Id, NativeMethods.IdCapacity), Text(first[i].Name, NativeMethods.NameCapacity), first[i].IsDefault != 0);

                    return devices;
                }
            }

            entries = new DeviceEntry[count];
        }

        throw new AudioBackendException("The list of output devices kept changing while it was read.");
    }

    public IAudioOutputDevice Open(string? deviceId, AudioFormat format, int periodFrames, IAudioRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.SampleRate, nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(format.Channels, nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(periodFrames);
        ObjectDisposedException.ThrowIf(_context.IsClosed, this);

        return new MiniaudioOutputDevice(_context, deviceId, format, periodFrames, Periods, renderer);
    }

    /// <summary>Devices that are still open keep the audio system alive until they are disposed.</summary>
    public void Dispose() => _context.Dispose();

    internal static void Check(int result, string action)
    {
        if (result != 0)
            throw new AudioBackendException($"Could not {action}: {NativeMethods.ErrorMessage(result)} (miniaudio {result}).");
    }

    internal static unsafe string Text(byte* bytes, int capacity)
    {
        var length = 0;
        while (length < capacity && bytes[length] != 0)
            length++;

        return Encoding.UTF8.GetString(bytes, length);
    }

    private static MiniaudioOutputBackend Create(bool useNullBackend)
    {
        NativeLibraryResolver.EnsureRegistered();

        try
        {
            var abi = NativeMethods.GetAbiVersion();
            if (abi != NativeMethods.AbiVersion)
                throw new AudioBackendException(
                    $"The native library {NativeMethods.Library} has interface version {abi}, but this build of Hibiki.Audio.Miniaudio needs {NativeMethods.AbiVersion}.");

            Check(NativeMethods.CreateContext(useNullBackend ? 1 : 0, out var context), "start the audio system");
            return new MiniaudioOutputBackend(context);
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new AudioBackendException(
                $"The native library {NativeMethods.Library} could not be loaded. It belongs in runtimes/{NativeLibraryResolver.RuntimeFolder()}/native next to the application; scripts/build-native builds it.",
                exception);
        }
    }
}
