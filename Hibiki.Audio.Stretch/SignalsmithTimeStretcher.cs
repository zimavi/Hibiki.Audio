using Hibiki.Audio.Backends;
using Hibiki.Audio.Stretch.Interop;

namespace Hibiki.Audio.Stretch;

/// <summary>
/// Time stretching by Signalsmith Stretch, at its default quality. It reads about 60 ms ahead and spreads a change of
/// speed or pitch over about as long.
/// </summary>
public sealed class SignalsmithTimeStretcher : ITimeStretcher
{
    private StretcherHandle? _handle;
    private int _channels;
    private bool _disposed;

    private SignalsmithTimeStretcher()
    {
    }

    /// <exception cref="AudioBackendException">The native library is missing or of another version.</exception>
    public static SignalsmithTimeStretcher Create()
    {
        NativeLibraryResolver.EnsureRegistered();
        int version;
        try
        {
            version = NativeMethods.GetAbiVersion();
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new AudioBackendException("The native library hibiki_stretch could not be loaded.", exception);
        }

        return version == NativeMethods.AbiVersion
            ? new SignalsmithTimeStretcher()
            : throw new AudioBackendException(
                $"hibiki_stretch has interface version {version}, this package needs {NativeMethods.AbiVersion}.");
    }

    public void Configure(AudioFormat format, int maximumBlockSize, double maximumSpeed)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _handle?.Dispose();
        _handle = NativeMethods.Create(format.Channels, format.SampleRate);
        if (_handle.IsInvalid)
            throw new AudioBackendException("The time stretcher could not be created.");

        _channels = format.Channels;
    }

    public int GetLead(double speed) => NativeMethods.GetLead(Handle, speed);

    public unsafe void Prime(ReadOnlySpan<float> input, double speed, double pitch)
    {
        // The speed is in the length of the input, which is GetLead(speed) frames.
        fixed (float* samples = input)
            NativeMethods.Prime(Handle, samples, input.Length / _channels, pitch);
    }

    public unsafe void Process(ReadOnlySpan<float> input, Span<float> output, double pitch)
    {
        var handle = Handle;
        fixed (float* from = input)
        fixed (float* to = output)
            NativeMethods.Process(handle, from, input.Length / _channels, to, output.Length / _channels, pitch);
    }

    public void Dispose()
    {
        _disposed = true;
        _handle?.Dispose();
        _handle = null;
    }

    private StretcherHandle Handle => _handle ?? throw new InvalidOperationException("The stretcher is not configured.");
}
