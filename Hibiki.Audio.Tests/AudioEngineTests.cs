using Hibiki.Audio.Backends;
using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.Tests;

public sealed class AudioEngineTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly VirtualOutputBackend _backend = new();
    private readonly List<string> _events = [];
    private readonly List<Exception> _errors = [];
    private AudioEngine _engine = null!;

    public ValueTask InitializeAsync()
    {
        _engine = new AudioEngineBuilder().UseOutput(_backend).Build();
        _engine.StateChanged += (_, e) => Record($"{e.Previous}>{e.Current}");
        _engine.Ended += (_, _) => Record("Ended");
        _engine.Error += (_, e) =>
        {
            lock (_errors)
                _errors.Add(e.Exception);
        };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _engine.DisposeAsync();

    private VirtualOutputDevice Device => _backend.Device!;

    private void Record(string text)
    {
        lock (_events)
            _events.Add(text);
    }

    private string Events()
    {
        lock (_events)
            return string.Join(", ", _events);
    }

    private static AudioSource Tone(long? length = null, bool canSeek = true, Action<ToneDecoder>? created = null) =>
        AudioSource.FromDecoder(format =>
        {
            var decoder = new ToneDecoder(format, length, canSeek);
            created?.Invoke(decoder);
            return decoder;
        });

    private static async Task Eventually(Func<bool> condition, string what = "the condition")
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < Timeout, $"Timed out waiting for {what}.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private Task InState(AudioEngineState state) => Eventually(() => _engine.State == state, $"state {state}");

    [Fact]
    public void A_new_engine_is_closed_with_nothing_loaded()
    {
        Assert.Equal(AudioEngineState.Closed, _engine.State);
        Assert.Null(_engine.SourceInfo);
        Assert.Null(_engine.Duration);
        Assert.False(_engine.CanSeek);
        Assert.Equal(TimeSpan.Zero, _engine.Position);
        Assert.Equal(new AudioFormat(48000, 2), _engine.Format);
        Assert.NotNull(_engine.Pipeline);
        Assert.False(Device.Running);
    }

    [Fact]
    public async Task Commands_that_need_an_open_source_throw_when_closed_and_close_does_nothing()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PlayAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PauseAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.StopAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.SeekAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));

        await _engine.CloseAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AudioEngineState.Closed, _engine.State);
    }

    [Fact]
    public async Task Opening_gives_stopped_with_the_source_described_and_the_device_idle_afterwards()
    {
        await _engine.OpenAsync(Tone(length: 96000), TestContext.Current.CancellationToken);

        Assert.Equal(AudioEngineState.Stopped, _engine.State);
        Assert.Equal("test-tone", _engine.SourceInfo!.Codec);
        Assert.Equal(TimeSpan.FromSeconds(2), _engine.Duration);
        Assert.True(_engine.CanSeek);
        Assert.Equal(TimeSpan.Zero, _engine.Position);

        // The device ran to take up the new source and is stopped once that is done.
        await Eventually(() => !Device.Running, "the idle device to stop");
        Assert.Equal(1, Device.Starts);
        await Eventually(() => Events() == "Closed>Stopped", "the event");
    }

    [Fact]
    public async Task A_file_without_a_decoder_backend_cannot_be_opened_and_leaves_the_engine_closed()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.OpenAsync(AudioSource.FromFile("x.flac"), TestContext.Current.CancellationToken));

        Assert.Equal(AudioEngineState.Closed, _engine.State);
    }

    [Fact]
    public async Task Playing_a_source_to_its_end_raises_ended_once_and_stops_the_device()
    {
        const int length = 24000;
        await _engine.OpenAsync(Tone(length), TestContext.Current.CancellationToken);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
        await InState(AudioEngineState.Ended);
        await Eventually(() => !Device.Running, "the device to stop after the end");
        await Eventually(() => Events().EndsWith("Ended, Playing>Ended"), "the events");

        Assert.Equal("Closed>Stopped, Stopped>Playing, Ended, Playing>Ended", Events());
        Assert.Equal(TimeSpan.FromSeconds(0.5), _engine.Position);

        var captured = Device.Captured();
        var frames = Enumerable.Range(0, captured.Length / 2).Select(i => captured[i * 2]).ToArray();
        Assert.InRange(frames.Count(s => s != 0), length - 600, length);
        Assert.InRange(frames.Max(), 0.49f, 0.51f);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task A_processor_that_delays_the_sound_is_taken_off_the_position_that_is_reported()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromMilliseconds(500), "playback to get going");
        await _engine.PauseAsync(TestContext.Current.CancellationToken);
        await Eventually(() => !Device.Running, "the idle device to stop");
        var before = _engine.Position;

        var registration = _engine.Pipeline.Register(AudioPipelineStage.Character, new SpyProcessor { Latency = _engine.Format.SampleRate / 10 });

        Assert.Equal(0.1, (before - _engine.Position).TotalSeconds, precision: 3);
        registration.Dispose();
        Assert.Equal(before, _engine.Position);
    }

    [Fact]
    public async Task Pause_holds_the_position_and_silences_the_device_and_play_carries_on()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromMilliseconds(300), "playback to get going");

        await _engine.PauseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Paused, _engine.State);
        await Eventually(() => !Device.Running, "the idle device to stop");

        var held = _engine.Position;
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(held, _engine.Position);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > held + TimeSpan.FromMilliseconds(200), "playback to resume");
        Assert.Equal(2, Device.Starts);
    }

    [Fact]
    public async Task A_processor_removed_while_paused_is_kept_to_fade_out_on_resume()
    {
        var processor = new SpyProcessor();
        var registration = _engine.Pipeline.Register(Pipeline.AudioPipelineStage.Character, processor);
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromMilliseconds(100), "playback to get going");
        await _engine.PauseAsync(TestContext.Current.CancellationToken);
        await Eventually(() => !Device.Running, "the idle device to stop");

        registration.Dispose();
        var before = processor.Processed;
        await Task.Delay(100, TestContext.Current.CancellationToken); // several ticks of the monitor
        Assert.Equal(0, processor.Disposed);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => processor.Disposed == 1, "the processor to be disposed after its fade");
        Assert.True(processor.Processed > before);
        Assert.False(processor.UsedAfterDispose);
    }

    [Fact]
    public async Task Redundant_commands_do_nothing()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await _engine.CloseAsync(TestContext.Current.CancellationToken);
        await _engine.CloseAsync(TestContext.Current.CancellationToken);

        // Events come later, on a thread of their own, in order: once this one's has come, all before it have.
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        const string expected = "Closed>Stopped, Stopped>Playing, Playing>Closed, Closed>Stopped";
        await Eventually(() => Events().Length >= expected.Length, "the events");
        Assert.Equal(expected, Events());
    }

    [Fact]
    public async Task Stop_rewinds_to_the_start()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromMilliseconds(300), "playback to get going");

        await _engine.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AudioEngineState.Stopped, _engine.State);
        Assert.Equal(TimeSpan.Zero, _engine.Position);
        await Eventually(() => !Device.Running, "the idle device to stop");
        Assert.Equal(TimeSpan.Zero, _engine.Position);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromMilliseconds(100), "playback from the start");
    }

    [Fact]
    public async Task Stop_closes_a_source_that_cannot_seek()
    {
        var made = new List<ToneDecoder>();
        await _engine.OpenAsync(Tone(canSeek: false, created: made.Add), TestContext.Current.CancellationToken);
        Assert.False(_engine.CanSeek);

        await _engine.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AudioEngineState.Closed, _engine.State);
        Assert.True(made[0].Disposed);
        Assert.Null(_engine.SourceInfo);
    }

    [Fact]
    public async Task Seeking_moves_the_position_in_every_state_without_changing_it()
    {
        // The virtual device runs faster than real time. Observe where each generation actually starts,
        // rather than imposing an upper bound on how far playback can get before the test resumes.
        long generation = -1;
        long firstStart = -1, secondStart = -1;
        using var tap = _engine.Pipeline.RegisterTap(Pipeline.AudioPipelineStage.Input, (_, in context) =>
        {
            if (context.StreamGeneration == generation)
                return;

            generation = context.StreamGeneration;
            if (Interlocked.Read(ref firstStart) == -1)
                Interlocked.Exchange(ref firstStart, context.FramePosition);
            else
                Interlocked.CompareExchange(ref secondStart, context.FramePosition, -1);
        });
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);

        await _engine.SeekAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal((AudioEngineState.Stopped, TimeSpan.FromSeconds(3)), (_engine.State, _engine.Position));

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromSeconds(3.2), "playback from the seek");
        Assert.Equal(3L * _engine.Format.SampleRate, Interlocked.Read(ref firstStart));

        await _engine.SeekAsync(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
        await Eventually(() => _engine.Position > TimeSpan.FromSeconds(7.1), "playback from the second seek");
        await Eventually(() => Interlocked.Read(ref secondStart) >= 0, "the second generation to render");
        Assert.Equal(7L * _engine.Format.SampleRate, Interlocked.Read(ref secondStart));

        await _engine.PauseAsync(TestContext.Current.CancellationToken);
        await _engine.SeekAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Paused, _engine.State);
        await Eventually(() => _engine.RenderedPosition == TimeSpan.FromSeconds(1), "the paused seek to be taken up");
        Assert.Equal(TimeSpan.FromSeconds(1), _engine.Position);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task A_seek_beyond_the_end_is_limited_to_the_length_and_a_seek_after_the_end_pauses()
    {
        await _engine.OpenAsync(Tone(length: 24000), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await InState(AudioEngineState.Ended);

        await _engine.SeekAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        Assert.Equal(AudioEngineState.Paused, _engine.State);
        Assert.Equal(TimeSpan.FromSeconds(0.5), _engine.Position);
    }

    [Fact]
    public async Task Playing_after_the_end_starts_again_from_the_start()
    {
        await _engine.OpenAsync(Tone(length: 24000), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await InState(AudioEngineState.Ended);
        await Eventually(() => !Device.Running);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
        await Eventually(() => _events.Count(e => e == "Ended") == 2 && _engine.State == AudioEngineState.Ended, "the second end");

        Assert.Empty(_errors);
    }

    [Fact]
    public async Task Seeking_or_negative_positions_are_checked()
    {
        await _engine.OpenAsync(Tone(canSeek: false), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<NotSupportedException>(() => _engine.SeekAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _engine.SeekAsync(TimeSpan.FromSeconds(-1), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Opening_replaces_what_was_open()
    {
        var made = new List<ToneDecoder>();
        await _engine.OpenAsync(Tone(created: made.Add), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromMilliseconds(200));

        await _engine.OpenAsync(Tone(length: 48000, created: made.Add), TestContext.Current.CancellationToken);

        Assert.True(made[0].Disposed);
        Assert.Equal(AudioEngineState.Stopped, _engine.State);
        Assert.Equal(TimeSpan.FromSeconds(1), _engine.Duration);
        Assert.Equal(TimeSpan.Zero, _engine.Position);
    }

    [Fact]
    public async Task A_source_that_does_not_open_leaves_the_engine_closed_and_it_can_be_used_again()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<IOException>(() =>
            _engine.OpenAsync(AudioSource.FromDecoder(_ => throw new IOException("not audio")), TestContext.Current.CancellationToken));
        Assert.Equal(AudioEngineState.Closed, _engine.State);
        await Eventually(() => !Device.Running, "the idle device to stop");

        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Stopped, _engine.State);
    }

    [Fact]
    public async Task A_decoder_that_fails_while_playing_faults_the_engine_until_something_is_opened()
    {
        await _engine.OpenAsync(AudioSource.FromDecoder(format => new FailingDecoder(format)), TestContext.Current.CancellationToken);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await InState(AudioEngineState.Faulted);
        await Eventually(() => !Device.Running, "the device to stop");
        await Eventually(() => { lock (_errors) return _errors.Count > 0; }, "the error");

        Assert.Equal("damaged", Assert.Single(_errors).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PlayAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.SeekAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));

        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Stopped, _engine.State);
    }

    [Fact]
    public async Task Close_works_from_faulted()
    {
        await _engine.OpenAsync(AudioSource.FromDecoder(format => new FailingDecoder(format)), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await InState(AudioEngineState.Faulted);

        await _engine.CloseAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AudioEngineState.Closed, _engine.State);
    }

    [Fact]
    public async Task A_device_that_will_not_start_makes_play_throw_and_changes_nothing()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await Eventually(() => !Device.Running);
        Device.FailStart = true;
        _backend.FailOpen = true;

        await Assert.ThrowsAsync<AudioBackendException>(() => _engine.PlayAsync(TestContext.Current.CancellationToken));

        Assert.Equal(AudioEngineState.Stopped, _engine.State);
        _backend.FailOpen = false;
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
    }

    [Fact]
    public async Task A_device_that_will_not_start_again_is_replaced()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await Eventually(() => !Device.Running);
        var first = Device;
        first.FailStart = true;

        await _engine.PlayAsync(TestContext.Current.CancellationToken);

        Assert.NotSame(first, Device);
        Assert.True(first.Disposed);
        Assert.True(Device.Running);
    }

    [Fact]
    public async Task A_device_that_stops_asking_for_audio_is_replaced_and_playback_goes_on()
    {
        var changes = 0;
        _engine.DeviceChanged += (_, _) => Interlocked.Increment(ref changes);
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => _engine.Position > TimeSpan.FromSeconds(0.1), "playback");
        var first = Device;

        first.Notify(AudioDeviceNotification.Lost);
        first.Stalled = true;
        var before = _engine.RenderedPosition;

        await Eventually(() => Device != first && Device.Running && Volatile.Read(ref changes) == 1, "the new device");
        await Eventually(() => _engine.RenderedPosition > before + TimeSpan.FromSeconds(0.1), "playback to go on");
        Assert.True(first.Disposed);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task A_device_that_cannot_be_replaced_faults_the_engine()
    {
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);

        _backend.FailOpen = true;
        Device.Stalled = true;

        await InState(AudioEngineState.Faulted);
        await Eventually(() => _errors.Count == 1, "the error");
        Assert.IsType<AudioBackendException>(_errors[0]);
        _engine.GetDiagnostics(); // with no device open

        _backend.FailOpen = false;
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        Assert.True(Device.Running);
    }

    [Fact]
    public async Task When_the_chosen_device_is_gone_the_default_takes_over()
    {
        var backend = new VirtualOutputBackend();
        await using var engine = new AudioEngineBuilder().UseOutput(backend, "headphones").Build();
        await engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await engine.PlayAsync(TestContext.Current.CancellationToken);

        backend.Missing = "headphones";
        backend.Device!.Stalled = true;

        // The engine takes a device after the backend has counted it: wait for both.
        await Eventually(() => backend.Opened.Count == 2 && engine.CurrentDevice is not null, "the new device");
        Assert.Equal(["headphones", null], backend.Opened);
        Assert.Equal(AudioEngineState.Playing, engine.State);

        backend.Missing = null; // plugged in again: the audio does not jump back, even at the next replacement
        backend.Device!.Stalled = true;
        await Eventually(() => backend.Opened.Count == 3 && engine.CurrentDevice is not null, "another device");
        Assert.Equal(["headphones", null, null], backend.Opened);
        Assert.True(engine.CurrentDevice!.IsDefault);
    }

    [Fact]
    public async Task Choosing_another_device_while_playing_carries_on_there()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var changes = 0;
        _engine.DeviceChanged += (_, _) => Interlocked.Increment(ref changes);
        await _engine.OpenAsync(Tone(), cancellation);
        await _engine.PlayAsync(cancellation);
        await Eventually(() => _engine.Position > TimeSpan.FromSeconds(0.1), "playback");
        var first = Device;
        var before = _engine.RenderedPosition;

        await _engine.SetDeviceAsync("headphones", cancellation);

        var second = Device;
        Assert.True(first.Disposed);
        Assert.True(second.Running);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
        Assert.Equal(new AudioDeviceInfo("headphones", "headphones", false), _engine.CurrentDevice);
        await Eventually(() => _engine.RenderedPosition > before + TimeSpan.FromSeconds(0.1), "playback to go on");
        await Eventually(() => Volatile.Read(ref changes) == 1, "the event");

        // Faded out of the old one and into the new one: no jump from sample to sample on either.
        Assert.All(first.Captured()[^64..], sample => Assert.Equal(0, sample));
        foreach (var captured in new[] { first.Captured(), second.Captured() })
        {
            var largest = 0f;
            for (var i = 2; i < captured.Length; i++)
                largest = Math.Max(largest, Math.Abs(captured[i] - captured[i - 2]));

            Assert.InRange(largest, 0, 0.1f);
        }
    }

    [Theory]
    [InlineData(false)] // cannot be opened
    [InlineData(true)] // opens, but will not start
    public async Task A_device_that_cannot_be_chosen_changes_nothing(bool opens)
    {
        var cancellation = TestContext.Current.CancellationToken;
        await _engine.OpenAsync(Tone(), cancellation);
        await _engine.PlayAsync(cancellation);
        var first = Device;
        if (opens)
            _backend.Unstartable = "headphones";
        else
            _backend.Missing = "headphones";

        await Assert.ThrowsAsync<AudioBackendException>(() => _engine.SetDeviceAsync("headphones", cancellation));

        var before = _engine.RenderedPosition;
        await Eventually(() => _engine.RenderedPosition > before + TimeSpan.FromSeconds(0.1), "playback to go on");
        Assert.True(first.Running);
        Assert.False(first.Disposed);
        Assert.True(_engine.CurrentDevice!.IsDefault);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
    }

    [Fact]
    public async Task A_device_chosen_while_stopped_is_used_at_the_next_play()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await _engine.OpenAsync(Tone(), cancellation);
        await Eventually(() => !Device.Running);

        await _engine.SetDeviceAsync("headphones", cancellation);
        var chosen = Device;
        await _engine.SetDeviceAsync("headphones", cancellation); // again: nothing to do

        Assert.Same(chosen, Device);
        Assert.False(chosen.Running);
        await _engine.PlayAsync(cancellation);
        Assert.True(chosen.Running);
        await _engine.SetDeviceAsync("", cancellation);
        Assert.True(_engine.CurrentDevice!.IsDefault);
    }

    [Fact]
    public async Task A_stream_moved_by_the_audio_system_is_only_reported()
    {
        var changes = 0;
        _engine.DeviceChanged += (_, _) => Interlocked.Increment(ref changes);
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        var first = Device;

        // The way miniaudio does it: stop (which it reports as lost), move, start again.
        first.Notify(AudioDeviceNotification.Lost);
        first.Stalled = true;
        await Task.Delay(100, TestContext.Current.CancellationToken);
        first.Stalled = false;
        first.Notify(AudioDeviceNotification.Rerouted);

        await Eventually(() => Volatile.Read(ref changes) == 1, "the event");
        Assert.Same(first, Device);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
        Assert.Empty(_errors);
    }

    [Fact]
    public async Task Volume_scales_the_output()
    {
        Assert.Equal(1f, _engine.Volume);
        _engine.Volume = 0.5f;
        await _engine.OpenAsync(Tone(length: 24000), TestContext.Current.CancellationToken);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await InState(AudioEngineState.Ended);

        Assert.InRange(Device.Captured().Max(), 0.24f, 0.26f);
        Assert.Throws<ArgumentOutOfRangeException>(() => _engine.Volume = -1);
    }

    [Fact]
    public async Task The_pipeline_processes_what_is_played()
    {
        long frames = 0;
        using var _ = _engine.Pipeline.Register(Pipeline.AudioPipelineStage.Character, (samples, in context) =>
        {
            Interlocked.Add(ref frames, context.FrameCount);
            samples.Clear();
        });
        await _engine.OpenAsync(Tone(length: 24000), TestContext.Current.CancellationToken);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await InState(AudioEngineState.Ended);

        Assert.Equal(24000, Interlocked.Read(ref frames));
        Assert.Equal(0f, Device.Captured().Max());
    }

    [Fact]
    public async Task Commands_called_together_run_one_at_a_time()
    {
        await _engine.OpenAsync(Tone(length: 480000), TestContext.Current.CancellationToken);

        var commands = Enumerable.Range(0, 20).Select(i => (i % 4) switch
        {
            0 => _engine.PlayAsync(TestContext.Current.CancellationToken),
            1 => _engine.SeekAsync(TimeSpan.FromSeconds(i), TestContext.Current.CancellationToken),
            2 => _engine.PauseAsync(TestContext.Current.CancellationToken),
            _ => _engine.StopAsync(TestContext.Current.CancellationToken),
        });
        await Task.WhenAll(commands).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        Assert.Empty(_errors);
        Assert.NotEqual(AudioEngineState.Faulted, _engine.State);
    }

    [Fact]
    public async Task Diagnostics_are_empty_with_nothing_open()
    {
        var diagnostics = _engine.GetDiagnostics();

        Assert.Equal((0L, 0L, TimeSpan.Zero, TimeSpan.Zero, 0),
            (diagnostics.Underruns, diagnostics.UnderrunFrames, diagnostics.Buffered, diagnostics.DecodedPosition, diagnostics.BypassedProcessors));

        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        await _engine.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.Zero, _engine.GetDiagnostics().Buffered);
        Assert.Equal(TimeSpan.Zero, _engine.DecodedPosition);
    }

    [Fact]
    public async Task Diagnostics_show_what_is_buffered_how_far_decoding_got_and_what_the_device_measured()
    {
        Device.Stats = new AudioOutputStats(10, 5120, 2, TimeSpan.FromMilliseconds(70), TimeSpan.FromMilliseconds(3), TimeSpan.FromMilliseconds(64));
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);

        // Stopped: the ring fills and stays full, to within the decoder's chunk.
        await Eventually(() => _engine.GetDiagnostics().Buffered > TimeSpan.FromMilliseconds(450), "the ring to fill");
        var diagnostics = _engine.GetDiagnostics();

        Assert.True(diagnostics.Buffered <= TimeSpan.FromMilliseconds(500));
        Assert.Equal(diagnostics.Buffered, diagnostics.DecodedPosition);
        Assert.Equal(diagnostics.DecodedPosition, _engine.DecodedPosition);
        Assert.Equal((2L, 70d, 3d, 64d),
            (diagnostics.LateCallbacks, diagnostics.LongestCallbackGap.TotalMilliseconds,
                diagnostics.LongestCallback.TotalMilliseconds, diagnostics.DeviceBuffer.TotalMilliseconds));
    }

    [Fact]
    public async Task A_decoder_that_cannot_keep_up_shows_as_underruns()
    {
        await _engine.OpenAsync(AudioSource.FromDecoder(format => new SlowDecoder(format)), TestContext.Current.CancellationToken);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);

        await Eventually(() => _engine.GetDiagnostics() is { Underruns: > 0, UnderrunFrames: > 0 }, "an underrun");
        Assert.Equal(AudioEngineState.Playing, _engine.State);
    }

    [Fact]
    public async Task Everything_in_the_pipeline_that_throws_is_reported_once_and_counted_while_registered()
    {
        using var processor = _engine.Pipeline.Register(
            Pipeline.AudioPipelineStage.Character, (_, in _) => throw new InvalidOperationException("effect"));
        using var tap = _engine.Pipeline.RegisterTap(
            Pipeline.AudioPipelineStage.PostProcessing, (_, in _) => throw new InvalidOperationException("tap"));
        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);

        await _engine.PlayAsync(TestContext.Current.CancellationToken);
        await Eventually(() => { lock (_errors) return _errors.Count >= 2; }, "both errors");
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(["effect", "tap"], _errors.Select(e => e.Message));
        Assert.Same(processor.Failure, _errors[0]);
        Assert.Same(tap.Failure, _errors[1]);
        Assert.Equal(AudioEngineState.Playing, _engine.State);
        Assert.Equal(2, _engine.GetDiagnostics().BypassedProcessors);

        processor.Dispose();
        Assert.Equal(1, _engine.GetDiagnostics().BypassedProcessors);
    }

    [Fact]
    public async Task Diagnostics_of_a_disposed_engine_throw()
    {
        await _engine.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => _engine.GetDiagnostics());
    }

    [Fact]
    public async Task The_device_format_is_the_open_devices_own_not_the_engines()
    {
        Assert.Equal(_engine.Format, _engine.DeviceFormat);
        _backend.RunsAt = new AudioFormat(96000, 6);

        await _engine.SetDeviceAsync("headphones", TestContext.Current.CancellationToken);

        Assert.Equal(new AudioFormat(96000, 6), _engine.DeviceFormat);
        Assert.Equal(new AudioFormat(48000, 2), _engine.Format);
    }

    [Fact]
    public async Task A_thread_that_runs_nothing_while_it_waits_can_block_on_every_command()
    {
        // Its own engine: one stuck in a command cannot be disposed, and the shared one is.
        var engine = new AudioEngineBuilder().UseOutput(new VirtualOutputBackend()).Build();
        var step = "starting";
        var done = new TaskCompletionSource();
        new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new NeverRuns());
                Block("open", engine.OpenAsync(Tone()));
                Block("set next", engine.SetNextAsync(Tone()));
                Block("play", engine.PlayAsync());
                Block("set device", engine.SetDeviceAsync("other"));
                Block("seek", engine.SeekAsync(TimeSpan.FromSeconds(1)));
                Block("pause", engine.PauseAsync());
                Block("stop", engine.StopAsync());
                Block("play again", engine.PlayAsync());
                Block("close", engine.CloseAsync());
                Block("open again", engine.OpenAsync(Tone()));
                Block("dispose", engine.DisposeAsync().AsTask());
                done.SetResult();
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
        }) { IsBackground = true }.Start();

        var finished = await Task.WhenAny(done.Task, Task.Delay(Timeout, TestContext.Current.CancellationToken));
        Assert.True(finished == done.Task, $"Stuck in: {step}.");
        await done.Task;

        void Block(string name, Task command)
        {
            step = name;
            command.GetAwaiter().GetResult();
        }
    }

    // What a UI thread looks like to a continuation while that thread is blocked.
    private sealed class NeverRuns : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    [Fact]
    public async Task No_event_is_raised_once_disposal_has_begun()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var raised = 0;
        _engine.StateChanged += (_, _) =>
        {
            Interlocked.Increment(ref raised);
            entered.Set();
            release.Wait(Timeout);
        };

        await _engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
        Assert.True(entered.Wait(Timeout, TestContext.Current.CancellationToken));
        await _engine.PlayAsync(TestContext.Current.CancellationToken); // its event waits behind the first

        var disposing = _engine.DisposeAsync();
        await Eventually(() => Xunit.Record.Exception(() => _engine.GetDevices()) is ObjectDisposedException, "disposal");
        release.Set();
        await disposing;

        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task Disposing_releases_everything_and_later_calls_throw()
    {
        var made = new List<ToneDecoder>();
        await _engine.OpenAsync(Tone(created: made.Add), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);

        await _engine.DisposeAsync();
        await _engine.DisposeAsync();

        Assert.True(made[0].Disposed);
        Assert.True(Device.Disposed);
        Assert.True(_backend.Disposed);
        Assert.False(Device.Running);
        Assert.Equal(AudioEngineState.Closed, _engine.State);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => _engine.PlayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Disposing_while_playing_and_seeking_releases_everything_every_time()
    {
        for (var i = 0; i < 40; i++)
        {
            var backend = new VirtualOutputBackend();
            var engine = new AudioEngineBuilder().UseOutput(backend).Build();
            await engine.OpenAsync(Tone(), TestContext.Current.CancellationToken);
            await engine.PlayAsync(TestContext.Current.CancellationToken);
            await Task.Delay(i % 7, TestContext.Current.CancellationToken);

            var seek = engine.SeekAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            await engine.DisposeAsync();
            try
            {
                await seek;
            }
            catch (ObjectDisposedException)
            {
            }

            Assert.True(backend.Device!.Disposed);
        }
    }

    [Fact]
    public async Task An_event_handler_may_call_the_engine_and_one_that_throws_does_no_harm()
    {
        var closed = new TaskCompletionSource();
        _engine.Ended += (_, _) => throw new InvalidOperationException("handler bug");
        _engine.StateChanged += async (_, e) =>
        {
            if (e.Current == AudioEngineState.Ended)
            {
                await _engine.CloseAsync(TestContext.Current.CancellationToken);
                closed.TrySetResult();
            }
        };

        await _engine.OpenAsync(Tone(length: 12000), TestContext.Current.CancellationToken);
        await _engine.PlayAsync(TestContext.Current.CancellationToken);

        await closed.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(AudioEngineState.Closed, _engine.State);
    }

    [Fact]
    public async Task The_builder_needs_an_output_and_disposes_it_when_the_device_will_not_open()
    {
        Assert.Throws<InvalidOperationException>(() => new AudioEngineBuilder().Build());

        var backend = new VirtualOutputBackend { FailOpen = true };
        Assert.Throws<AudioBackendException>(() => new AudioEngineBuilder().UseOutput(backend).Build());
        Assert.True(backend.Disposed);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_builder_settings_reach_the_engine()
    {
        var backend = new VirtualOutputBackend();
        await using var engine = new AudioEngineBuilder()
            .UseOutput(backend)
            .WithFormat(new AudioFormat(44100, 1))
            .WithPeriod(256)
            .WithRing(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50))
            .Build();

        Assert.Equal(new AudioFormat(44100, 1), engine.Format);
        Assert.Equal(256, backend.Device!.PeriodFrames);
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioEngineBuilder().WithRing(TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioEngineBuilder().WithPeriod(1));
    }

    /// <summary>Gives 256 frames every 30 ms, far below real time.</summary>
    private sealed class SlowDecoder(AudioFormat format) : IAudioDecoder
    {
        public AudioSourceInfo Info { get; } = new("slow", format.SampleRate, format.Channels);

        public long? Length => null;

        public bool CanSeek => false;

        public int Read(Span<float> destination)
        {
            Thread.Sleep(30);
            var frames = Math.Min(destination.Length / format.Channels, 1024);
            destination[..(frames * format.Channels)].Fill(0.1f);
            return frames;
        }

        public void Seek(long frame) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class FailingDecoder(AudioFormat format) : IAudioDecoder
    {
        private int _given;

        public AudioSourceInfo Info { get; } = new("failing", format.SampleRate, format.Channels);

        public long? Length => null;

        public bool CanSeek => true;

        public int Read(Span<float> destination)
        {
            var frames = Math.Min(destination.Length / format.Channels, 30000 - _given); // more than the ring holds, so it fails while playing
            if (frames <= 0)
                throw new InvalidOperationException("damaged");

            destination[..(frames * format.Channels)].Fill(0.1f);
            _given += frames;
            return frames;
        }

        public void Seek(long frame) => _given = (int)frame;

        public void Dispose()
        {
        }
    }
}
