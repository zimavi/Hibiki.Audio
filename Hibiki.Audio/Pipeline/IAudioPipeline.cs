namespace Hibiki.Audio.Pipeline;

/// <summary>
/// The DSP chain. Entries run by stage, then priority, then registration order. Registering and removing may be done
/// from any thread except from inside a callback; a change takes effect at the next block. While audio is playing, a
/// processor or callback comes in and goes out by a 5 ms fade between its input and its output; after a pause the fade
/// happens on resuming, and after a seek, stop or open there is none.
/// </summary>
public interface IAudioPipeline
{
    IAudioRegistration Register(
        AudioPipelineStage stage,
        AudioProcessingCallback callback,
        AudioProcessingPriority priority = AudioProcessingPriority.Normal);

    IAudioRegistration Register(AudioPipelineStage stage, AudioProcessingCallback callback, int priority);

    /// <summary>
    /// Prepares the processor and takes ownership of it. If this throws, ownership stays with the caller.
    /// </summary>
    IAudioRegistration Register(
        AudioPipelineStage stage,
        IAudioProcessor processor,
        AudioProcessingPriority priority = AudioProcessingPriority.Normal);

    IAudioRegistration Register(AudioPipelineStage stage, IAudioProcessor processor, int priority);

    IAudioRegistration RegisterTap(
        AudioPipelineStage stage,
        AudioTapCallback tap,
        AudioProcessingPriority priority = AudioProcessingPriority.Normal);

    IAudioRegistration RegisterTap(AudioPipelineStage stage, AudioTapCallback tap, int priority);

    /// <summary>
    /// Runs <paramref name="changes"/> and makes every registration and removal made in it take effect at the same
    /// block. If it throws, none of them do: the chain stays as it was, and processors registered inside it stay with
    /// the caller.
    /// </summary>
    /// <param name="changes">
    /// Synchronous, registers and removes on this thread only, and waits for nothing: other threads' changes to the
    /// pipeline wait until it returns.
    /// </param>
    void Update(Action changes);
}

/// <summary>
/// One entry of the chain. Disposing it asks for removal and returns at once: a processor or callback keeps running
/// until it has faded out (after a pause, until playback resumes), and a block already being processed may still be running a tap.
/// </summary>
public interface IAudioRegistration : IDisposable
{
    /// <summary>
    /// The entry threw and is no longer called. A processor or callback that throws also leaves its block silent;
    /// a tap does not, since it cannot have changed it.
    /// </summary>
    bool IsBypassed { get; }

    /// <summary>What the entry threw, from processing, resetting or disposing it; otherwise null.</summary>
    Exception? Failure { get; }
}
