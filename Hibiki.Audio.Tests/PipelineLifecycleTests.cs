using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Tests;

public class PipelineLifecycleTests
{
    private const AudioPipelineStage Stage = AudioPipelineStage.Character;
    private readonly AudioPipeline _pipeline = new(TestAudio.Stereo, 512);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public void A_removed_callback_is_not_called_again_and_removing_twice_is_harmless()
    {
        var calls = 0;
        var registration = _pipeline.Register(Stage, (Span<float> _, in AudioProcessingContext _) => calls++);
        _pipeline.Run(new float[8]);

        registration.Dispose();
        registration.Dispose();
        _pipeline.Run(new float[8]);

        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_processor_is_prepared_once_before_it_is_first_called()
    {
        var processor = new SpyProcessor();

        _pipeline.Register(Stage, processor);

        Assert.Equal((1, 0), (processor.Prepared, processor.Processed));
    }

    [Fact]
    public void Registering_warms_a_processor_up_on_a_full_block_of_silence_and_then_resets_it()
    {
        List<string> calls = [];
        var processor = new SpyProcessor
        {
            OnPrepare = () => calls.Add("prepare"),
            OnWarmUp = (samples, context) => calls.Add(
                $"{context.FrameCount} {context.Channels} {context.Stage} {context.IsDiscontinuity}, "
                + $"{samples.Length} samples, {samples.Count(sample => sample != 0)} not silent"),
            OnWarmUpReset = () => calls.Add("reset"),
        };

        _pipeline.Register(Stage, processor);

        Assert.Equal(["prepare", "512 2 Character True, 1024 samples, 0 not silent", "reset"], calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_processor_that_fails_its_warm_up_is_not_registered_and_stays_with_the_caller(bool inProcess)
    {
        var processor = new SpyProcessor
        {
            OnWarmUp = (_, _) => { if (inProcess) throw new NotSupportedException(); },
            OnWarmUpReset = () => throw new NotSupportedException(),
        };

        Assert.Throws<NotSupportedException>(() => _pipeline.Register(Stage, processor));
        _pipeline.Run(new float[8]);
        _pipeline.Collect(quiescent: true);

        Assert.Equal((0, 0), (processor.Processed, processor.Disposed));
    }

    [Fact]
    public void A_removed_processor_is_disposed_only_after_a_later_block()
    {
        var processor = new SpyProcessor();
        var registration = _pipeline.Register(Stage, processor);
        _pipeline.Run(new float[8]);

        registration.Dispose();
        _pipeline.Collect();
        Assert.Equal(0, processor.Disposed);

        _pipeline.Run(new float[8]);
        Assert.Equal(0, processor.Disposed); // never on the rendering thread
        _pipeline.Collect();

        Assert.Equal((1, 1), (processor.Processed, processor.Disposed));
    }

    [Fact]
    public void Changes_made_in_an_update_all_take_effect_at_the_same_block()
    {
        var old = new SpyProcessor();
        var added = new SpyProcessor();
        var registration = _pipeline.Register(Stage, old);

        _pipeline.Update(() =>
        {
            registration.Dispose();
            _pipeline.Register(Stage, added);

            _pipeline.Run(new float[8]); // a block in the middle of the update still runs the old chain
            _pipeline.Collect();
        });
        Assert.Equal((1, 0, 0), (old.Processed, added.Processed, old.Disposed));

        _pipeline.Collect();
        Assert.Equal(0, old.Disposed); // no block has finished without it yet

        _pipeline.Run(new float[8]);
        _pipeline.Collect();
        Assert.Equal((1, 1, 1), (old.Processed, added.Processed, old.Disposed));
    }

    [Fact]
    public void An_update_that_throws_changes_nothing_and_leaves_its_processors_with_the_caller()
    {
        var old = new SpyProcessor();
        var added = new SpyProcessor();
        var registration = _pipeline.Register(Stage, old);

        Assert.Throws<InvalidOperationException>(() => _pipeline.Update(() =>
        {
            registration.Dispose();
            _pipeline.Register(Stage, added);
            _pipeline.Register(Stage, new SpyProcessor { OnPrepare = () => throw new InvalidOperationException() });
        }));
        _pipeline.Run(new float[8]);
        _pipeline.Collect(quiescent: true);

        Assert.Equal((1, 0, 0, 0), (old.Processed, old.Disposed, added.Processed, added.Disposed));

        _pipeline.Register(Stage, added); // not held on to
        registration.Dispose(); // and the restored entry can still be removed
        _pipeline.Run(new float[8]);
        Assert.Equal((1, 1), (old.Processed, added.Processed));
    }

    [Fact]
    public void An_inner_update_that_throws_takes_back_only_its_own_changes()
    {
        var kept = new SpyProcessor();
        var dropped = new SpyProcessor();

        _pipeline.Update(() =>
        {
            _pipeline.Register(Stage, kept);
            Assert.Throws<InvalidOperationException>(() => _pipeline.Update(() =>
            {
                _pipeline.Register(Stage, dropped);
                throw new InvalidOperationException();
            }));
            _pipeline.Run(new float[8]); // still nothing published
        });
        _pipeline.Run(new float[8]);

        Assert.Equal((1, 0), (kept.Processed, dropped.Processed));
    }

    [Fact]
    public void A_removed_processor_is_disposed_at_once_when_nothing_renders()
    {
        var processor = new SpyProcessor();
        _pipeline.Register(Stage, processor).Dispose();

        _pipeline.Collect(quiescent: true);

        Assert.Equal(1, processor.Disposed);
    }

    [Fact]
    public async Task A_processor_removed_during_a_block_runs_it_to_the_end_and_changes_show_at_the_next_one()
    {
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var block = 0;
        _pipeline.Register(AudioPipelineStage.Input, (Span<float> _, in AudioProcessingContext _) =>
        {
            if (block++ > 0)
                return;

            inside.Set();
            release.Wait();
        });
        var removed = new SpyProcessor();
        var registration = _pipeline.Register(Stage, removed);
        var added = new SpyProcessor();

        var rendering = Task.Run(() => _pipeline.Run(new float[8]), Cancellation);
        inside.Wait(Cancellation);
        registration.Dispose();
        _pipeline.Register(Stage, added);
        _pipeline.Collect();
        var disposedWhileRendering = removed.Disposed;
        release.Set();
        await rendering;

        Assert.Equal((0, 1, 0), (disposedWhileRendering, removed.Processed, added.Processed));
        _pipeline.Collect(); // the finished block still used the old chain
        Assert.Equal(0, removed.Disposed);

        _pipeline.Run(new float[8]);
        _pipeline.Collect();
        Assert.Equal((1, 1, 1), (removed.Processed, removed.Disposed, added.Processed));
    }

    [Fact]
    public void Disposing_the_pipeline_disposes_every_processor_once_and_refuses_new_ones()
    {
        var active = new SpyProcessor();
        var retired = new SpyProcessor();
        var registration = _pipeline.Register(Stage, active);
        _pipeline.Register(Stage, retired).Dispose();

        _pipeline.Dispose();
        _pipeline.Dispose();
        registration.Dispose();

        Assert.Equal((1, 1), (active.Disposed, retired.Disposed));
        Assert.Throws<ObjectDisposedException>(() => _pipeline.Register(Stage, new SpyProcessor()));
    }

    [Fact]
    public void An_instance_can_be_registered_only_once_even_while_it_waits_for_disposal()
    {
        var processor = new SpyProcessor();
        var registration = _pipeline.Register(Stage, processor);
        Assert.Throws<InvalidOperationException>(() => _pipeline.Register(Stage, processor));

        registration.Dispose();

        Assert.Throws<InvalidOperationException>(() => _pipeline.Register(Stage, processor));
        Assert.Equal(1, processor.Prepared);
    }

    [Fact]
    public void A_processor_that_cannot_be_prepared_stays_with_the_caller()
    {
        var fail = true;
        var processor = new SpyProcessor { OnPrepare = () => { if (fail) throw new NotSupportedException(); } };
        Assert.Throws<NotSupportedException>(() => _pipeline.Register(Stage, processor));
        _pipeline.Run(new float[8]);
        Assert.Equal((0, 0), (processor.Processed, processor.Disposed));

        fail = false;
        _pipeline.Register(Stage, processor);
        _pipeline.Run(new float[8]);

        Assert.Equal(1, processor.Processed);
    }

    [Fact]
    public void A_throwing_processor_silences_its_block_and_is_bypassed_while_the_rest_run()
    {
        var thrown = new InvalidOperationException("broken");
        var broken = new SpyProcessor { OnProcess = () => throw thrown };
        var registration = _pipeline.Register(Stage, broken);
        var after = new SpyProcessor();
        _pipeline.Register(AudioPipelineStage.PostProcessing, after);

        var first = TestAudio.Filled(8, 0.5f);
        _pipeline.Run(first);
        var second = TestAudio.Filled(8, 0.5f);
        _pipeline.Run(second);

        Assert.All(first, x => Assert.Equal(0, x));
        Assert.All(second, x => Assert.Equal(0.5f, x));
        Assert.Equal((1, 2), (broken.Processed, after.Processed));
        Assert.True(registration.IsBypassed);
        Assert.Same(thrown, registration.Failure);
    }

    [Fact]
    public void A_callback_that_failed_halfway_leaves_no_partial_audio_and_can_be_registered_again()
    {
        var fail = true;
        AudioProcessingCallback callback = (Span<float> s, in AudioProcessingContext _) =>
        {
            s[0] = 100;
            if (fail)
                throw new InvalidOperationException();
        };
        var registration = _pipeline.Register(Stage, callback);
        var samples = TestAudio.Filled(8, 0.5f);
        _pipeline.Run(samples);
        Assert.All(samples, x => Assert.Equal(0, x));

        fail = false;
        registration.Dispose();
        var again = _pipeline.Register(Stage, callback);
        _pipeline.Run(samples);

        Assert.Equal(100, samples[0]);
        Assert.False(again.IsBypassed);
    }

    [Fact]
    public void A_throwing_tap_is_bypassed_and_the_audio_is_left_alone()
    {
        var calls = 0;
        var registration = _pipeline.RegisterTap(Stage, (ReadOnlySpan<float> _, in AudioProcessingContext _) =>
        {
            calls++;
            throw new InvalidOperationException();
        });
        var samples = TestAudio.Filled(8, 0.5f);

        _pipeline.Run(samples);
        _pipeline.Run(samples);

        Assert.All(samples, x => Assert.Equal(0.5f, x));
        Assert.Equal(1, calls);
        Assert.True(registration.IsBypassed);
    }

    [Fact]
    public void Reset_reaches_every_working_processor_and_one_that_throws_is_bypassed()
    {
        var broken = new SpyProcessor { OnReset = () => throw new InvalidOperationException() };
        var registration = _pipeline.Register(AudioPipelineStage.Input, broken);
        var healthy = new SpyProcessor();
        _pipeline.Register(Stage, healthy);

        _pipeline.Reset();
        _pipeline.Reset();
        _pipeline.Run(new float[8]);

        Assert.Equal((1, 0, 2, 1), (broken.Resets, broken.Processed, healthy.Resets, healthy.Processed));
        Assert.True(registration.IsBypassed);
    }

    [Fact]
    public void A_processor_that_cannot_be_disposed_does_not_keep_the_others_alive()
    {
        var thrown = new InvalidOperationException();
        var registration = _pipeline.Register(AudioPipelineStage.Input, new SpyProcessor { OnDispose = () => throw thrown });
        var other = new SpyProcessor();
        _pipeline.Register(Stage, other);

        _pipeline.Dispose();

        Assert.Equal(1, other.Disposed);
        Assert.Same(thrown, registration.Failure);
    }

    [Fact]
    public async Task Registering_and_removing_while_rendering_never_uses_a_disposed_processor()
    {
        using var stop = new CancellationTokenSource();
        var processors = new System.Collections.Concurrent.ConcurrentBag<SpyProcessor>();
        var order = new List<int>();
        var broken = 0;
        var rendering = Task.Run(() =>
        {
            var samples = new float[1024]; // longer than a fade, so removed processors do get collected
            while (!stop.IsCancellationRequested)
            {
                order.Clear();
                _pipeline.Run(samples, atOnce: false);
                for (var i = 1; i < order.Count; i++)
                    broken += order[i - 1] > order[i] ? 1 : 0;
            }
        }, Cancellation);

        var control = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            var random = new Random(worker);
            for (var i = 0; i < 500; i++)
            {
                var priority = random.Next(-5, 5);
                var processor = new SpyProcessor { OnProcess = () => order.Add(priority) };
                processors.Add(processor);
                var registration = _pipeline.Register(Stage, processor, priority);
                if (random.Next(2) == 0)
                    Thread.Yield();

                registration.Dispose();
                _pipeline.Collect();
            }
        }, Cancellation)).ToArray();

        await Task.WhenAll(control);
        await stop.CancelAsync();
        await rendering;
        _pipeline.Collect(quiescent: true);

        Assert.Equal(0, broken);
        Assert.Equal(2000, processors.Count);
        Assert.All(processors, p => Assert.Equal((1, false), (p.Disposed, p.UsedAfterDispose)));
    }
}
