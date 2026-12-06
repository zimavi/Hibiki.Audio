namespace Hibiki.Audio.Pipeline;

/// <summary>
/// The DSP chain. Entries run by stage, then priority, then registration order. Registering and removing may be done
/// from any thread except from inside a callback; a change takes effect at the next block.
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
}

/// <summary>
/// One entry of the chain. Disposing it asks for removal and returns at once: a block already being processed may
/// still be running the entry.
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
