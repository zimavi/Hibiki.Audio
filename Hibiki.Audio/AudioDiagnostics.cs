namespace Hibiki.Audio;

/// <summary>What <see cref="AudioEngine.GetDiagnostics"/> saw. Counts and longest times are since the engine was built.</summary>
/// <param name="Underruns">Times the ring ran dry while playing: the decoder did not keep up.</param>
/// <param name="UnderrunFrames">Frames of silence played in place of the missing audio, the wait to refill included.</param>
/// <param name="LateCallbacks">
/// Device callbacks that came after the whole device buffer had run out: heard as dropouts. A garbage collection pause
/// is a likely cause.
/// </param>
/// <param name="LongestCallbackGap">The longest time between the starts of two device callbacks.</param>
/// <param name="LongestCallback">The longest time one callback took, processors included.</param>
/// <param name="DeviceBuffer">How much audio the device buffer holds.</param>
/// <param name="Buffered">How much decoded audio is waiting in the ring.</param>
/// <param name="DecodedPosition">How far the source has been decoded.</param>
/// <param name="BypassedProcessors">Registered processors, callbacks and taps that threw and are no longer called.</param>
public sealed record AudioDiagnostics(
    long Underruns,
    long UnderrunFrames,
    long LateCallbacks,
    TimeSpan LongestCallbackGap,
    TimeSpan LongestCallback,
    TimeSpan DeviceBuffer,
    TimeSpan Buffered,
    TimeSpan DecodedPosition,
    int BypassedProcessors);
