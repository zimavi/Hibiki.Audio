using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Tests;

public class AudioRendererTests
{
    private const int Latency = 240; // the safety stage's delay at 48 kHz
    private const int Ramp = 240; // 5 ms
    private const int Block = 512;
    private const int Prefill = 200;

    private readonly PcmRingBuffer _ring = new(1, 8192);
    private readonly AudioPipeline _pipeline = new(new AudioFormat(48000, 1), Block);
    private readonly AudioRenderer _renderer;

    public AudioRendererTests()
    {
        _renderer = new AudioRenderer(_ring, _pipeline, new OutputSafetyStage(new AudioFormat(48000, 1)), new AudioFormat(48000, 1), Block, Prefill);
    }

    /// <summary>Source frame <paramref name="frame"/> as a sample: never zero, unique, and below 1 for 900,000 frames.</summary>
    private static float Sample(long frame) => (frame + 1) * 1e-6f;

    /// <summary>The fade-in's gain for the audio frame that is <paramref name="since"/> frames into a generation.</summary>
    private static float FadeIn(long since) => (float)Math.Min(since + 1, Ramp) / Ramp;

    /// <summary>What comes out for source frames from <paramref name="source"/>, the first one being the start of a fade-in.</summary>
    private static IEnumerable<float> Faded(long source, int count) =>
        Enumerable.Range(0, count).Select(i => Sample(source + i) * FadeIn(i));

    /// <summary>What comes out for source frames while the fade-out runs from full to nothing.</summary>
    private static IEnumerable<float> FadedOut(long source) =>
        Enumerable.Range(0, Ramp).Select(j => Sample(source + j) * ((float)(Ramp - 1 - j) / Ramp));

    private static IEnumerable<float> Plain(long source, int count) =>
        Enumerable.Range(0, count).Select(i => Sample(source + i));

    /// <summary>Starts a generation and writes this many frames of <see cref="Sample"/>.</summary>
    private void Start(int frames, long generation = 1, long sourceFrame = 0, bool play = true)
    {
        _renderer.BeginGeneration(generation);
        _renderer.PublishStart(generation, _ring.WritePosition, sourceFrame);
        Write(frames, sourceFrame);
        _renderer.Playing = play;
    }

    private void Write(int frames, long sourceFrame) =>
        Assert.Equal(frames, _ring.Write([.. Plain(sourceFrame, frames)]));

    private void WriteConstant(int frames, float value) =>
        Assert.Equal(frames, _ring.Write(TestAudio.Filled(frames, value)));

    private float[] Pull(int frames, int calls = 1)
    {
        var output = new List<float>();
        for (var i = 0; i < calls; i++)
        {
            var block = new float[frames];
            _renderer.Render(block);
            output.AddRange(block);
        }

        return [.. output];
    }

    private static float[] Silence(int frames) => new float[frames];

    [Theory]
    [InlineData(1000, true)] // up to where the next track begins
    [InlineData(1001, false)] // a frame of it has been taken
    public void A_track_that_follows_on_can_be_cut_off_until_it_is_taken(int pulled, bool cut)
    {
        Start(1000);
        _renderer.PublishBoundary(1, 1000, 7);
        Write(500, 0);
        _renderer.PublishEnd(1, 1500);
        Pull(pulled);

        Assert.Equal(cut, _renderer.TryCut(1000));

        Assert.Equal(cut ? 1000 : 1500, _ring.WritePosition);
        Assert.Equal(cut ? 0 : 7, _renderer.TrackPosition.Track);
        Assert.Equal(cut ? 1000 : 1, _renderer.Position.Frame);
    }

    [Theory]
    [InlineData(600, true)]
    [InlineData(1000, false)] // already there
    public void An_end_can_be_taken_back_until_it_is_reached(int pulled, bool retracted)
    {
        Start(1000);
        _renderer.PublishEnd(1, 1000);
        Pull(pulled);

        Assert.Equal(retracted, _renderer.TryRetractEnd());
    }

    [Fact]
    public void Nothing_loaded_plays_silence_and_leaves_the_ring_alone()
    {
        Write(1000, 0);

        Assert.Equal(Silence(600), Pull(300, 2));
        Assert.Equal((0L, 0L, 1000), (_renderer.Generation, _ring.ReadPosition, _ring.AvailableFrames));
        Assert.True(_renderer.IsSilent);
    }

    [Fact]
    public void Audio_comes_out_in_order_after_the_safety_stage_delay_fading_in()
    {
        Start(2000);

        var output = Pull(1000, 2);

        Assert.Equal(Silence(Latency), output[..Latency]);
        Assert.Equal(Faded(0, Ramp), output[Latency..(Latency + Ramp)]);
        Assert.Equal(Plain(Ramp, 2000 - Latency - Ramp), output[(Latency + Ramp)..]);
        Assert.Equal((1L, 2000L), _renderer.Position);
        Assert.False(_renderer.IsSilent);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(513)]
    [InlineData(3000)]
    public void The_size_of_the_devices_buffer_makes_no_difference(int callback)
    {
        Start(6000);
        var calls = (int)Math.Ceiling(5000.0 / callback);

        var output = Pull(callback, calls)[..5000];

        Assert.Equal(Faded(0, Ramp), output[Latency..(Latency + Ramp)]);
        Assert.Equal(Plain(Ramp, 5000 - Latency - Ramp), output[(Latency + Ramp)..]);
    }

    [Fact]
    public void The_pipeline_gets_blocks_no_larger_than_the_maximum_with_their_place_in_the_source_before_any_fade()
    {
        var seen = new List<(int Frames, long Position, long Generation, bool Discontinuity, float First)>();
        _pipeline.Register(AudioPipelineStage.Input, (Span<float> s, in AudioProcessingContext c) =>
            seen.Add((c.FrameCount, c.FramePosition, c.StreamGeneration, c.IsDiscontinuity, s[0])));
        Start(2000, sourceFrame: 7000);

        Pull(1300);

        Assert.Equal(
            [(512, 7000L, 1L, true, Sample(7000)), (512, 7512L, 1L, false, Sample(7512)), (276, 8024L, 1L, false, Sample(8024))],
            seen);
    }

    [Fact]
    public void A_change_to_the_chain_is_faded_while_playing_and_on_resume_but_not_after_a_new_generation()
    {
        Start(0);
        WriteConstant(4000, 0.5f);
        Pull(1000);

        IAudioRegistration Mute() => _pipeline.Register(
            AudioPipelineStage.Character, (Span<float> samples, in AudioProcessingContext _) => samples.Clear());

        var mute = Mute();
        var muting = Pull(512);

        _renderer.Playing = false;
        Pull(512);
        mute.Dispose();
        _renderer.Playing = true;
        var resumed = Pull(512);

        _renderer.Playing = false;
        Pull(512);
        Mute();
        Start(0, generation: 2);
        WriteConstant(2000, 0.5f);
        var sought = Pull(1000);

        // Each is heard after the safety stage's delay.
        for (var i = 0; i < Ramp; i++)
        {
            Assert.Equal(0.5f * (1 - (i + 1f) / Ramp), muting[Latency + i], 5);
            Assert.Equal(0.5f * (i + 1f) / Ramp, resumed[Latency + i], 5);
        }

        Assert.All(sought[Latency..], x => Assert.Equal(0, x));
    }

    [Fact]
    public void Pausing_fades_out_over_five_milliseconds_then_holds_and_resuming_fades_in_losing_nothing()
    {
        Start(3000);
        var first = Pull(700); // the audio leaving by now is frames 0 to 459

        _renderer.Playing = false;
        var fading = Pull(700);
        var held = _renderer.Position;
        var silentWhilePaused = _renderer.IsSilent;
        var paused = Pull(500);
        _renderer.Playing = true;
        var rest = Pull(1000);

        Assert.Equal(FadedOut(460), fading[..Ramp]);
        Assert.All(fading[Ramp..], x => Assert.Equal(0, x));
        Assert.Equal((1L, 940L), held); // the fade used up 240 frames of the ring, no more
        Assert.True(silentWhilePaused);
        Assert.Equal(Silence(500), paused);
        Assert.Equal((1L, 1940L), _renderer.Position);
        Assert.Equal(Enumerable.Range(0, Ramp).Select(j => Sample(700 + j) * FadeIn(j)), rest[..Ramp]);
        Assert.Equal(Plain(700 + Ramp, 1000 - Ramp), rest[Ramp..]);
        Assert.False(_renderer.IsSilent);
        Assert.NotEmpty(first);
    }

    [Fact]
    public void A_fade_never_jumps_whenever_it_is_reversed()
    {
        _renderer.BeginGeneration(1);
        _renderer.PublishStart(1, 0, 0);
        WriteConstant(8000, 0.5f);
        _renderer.Playing = true;

        var output = new List<float>();
        output.AddRange(Pull(Latency + 100)); // the fade-in has made it 100 frames in
        _renderer.Playing = false;
        output.AddRange(Pull(60)); // fading out again, part of the way
        _renderer.Playing = true;
        output.AddRange(Pull(1000));

        var largestStep = output.Zip(output.Skip(1), (a, b) => Math.Abs(b - a)).Max();
        Assert.True(largestStep <= 0.5f / Ramp * 1.001f, largestStep.ToString());
        Assert.Equal(0.5f, output[^1]);
    }

    [Fact]
    public void A_ring_that_runs_dry_plays_silence_waits_for_the_prefill_and_reports_the_discontinuity()
    {
        var seen = new List<(int Frames, bool Discontinuity)>();
        _pipeline.Register(AudioPipelineStage.Input, (Span<float> s, in AudioProcessingContext c) => seen.Add((c.FrameCount, c.IsDiscontinuity)));
        Start(300);

        var dry = Pull(1000);

        // The fade-in is still going when the audio runs out at 300 (the output is 240 behind), and the fade-out takes over.
        Assert.Equal(Faded(0, 60), dry[Latency..(Latency + 60)]);
        Assert.All(dry[(Latency + 60 + 60)..], x => Assert.Equal(0, x)); // 60 frames down from 60, then silence
        Assert.Equal(1, _renderer.UnderrunEvents);
        Assert.Equal(700, _renderer.UnderrunFrames);
        Assert.Equal(300L, _renderer.Position.Frame);
        Assert.Equal([(300, true)], seen);

        Write(Prefill - 1, 300);
        var waiting = Pull(500);
        Assert.Equal(Silence(500), waiting);
        Assert.Equal(1200, _renderer.UnderrunFrames);

        Write(1, 300 + Prefill - 1);
        Write(1000, 300 + Prefill);
        var resumed = Pull(1000);

        Assert.Equal(1, _renderer.UnderrunEvents);
        Assert.Equal([(512, true), (488, false)], seen[^2..]);
        Assert.Equal(300L + 1000, _renderer.Position.Frame);
        Assert.Equal(Silence(Latency), resumed[..Latency]);
        Assert.Equal(Faded(300, Ramp), resumed[Latency..(Latency + Ramp)]);
        Assert.Equal(Plain(300 + Ramp, 1000 - Latency - Ramp), resumed[(Latency + Ramp)..]);
    }

    [Fact]
    public void The_edges_of_an_underrun_fade_over_the_last_and_the_first_five_milliseconds_without_a_jump()
    {
        _renderer.BeginGeneration(1);
        _renderer.PublishStart(1, 0, 0);
        WriteConstant(2000, 0.5f);
        _renderer.Playing = true;

        var output = new List<float>(Pull(3000)); // the ring is empty from frame 2000, the audio leaves 240 later
        WriteConstant(Prefill, 0.5f);
        WriteConstant(2000, 0.5f);
        output.AddRange(Pull(1000));

        var largestStep = output.Zip(output.Skip(1), (a, b) => Math.Abs(b - a)).Max();
        Assert.True(largestStep <= 0.5f / Ramp * 1.001f, largestStep.ToString());
        Assert.Equal(1, _renderer.UnderrunEvents);

        // The last 240 frames fade out exactly as the tail leaves, then silence, then 240 silent frames of
        // delay and a fade-in.
        Assert.Equal(0.5f, output[2000 - 1]);
        Assert.Equal(Enumerable.Range(0, Ramp).Select(j => 0.5f * ((float)(Ramp - 1 - j) / Ramp)), output.Skip(2000).Take(Ramp));
        Assert.All(output.Skip(2000 + Ramp).Take(3000 - 2000 - Ramp), x => Assert.Equal(0, x));
        var resumed = output.Skip(3000).ToArray();
        Assert.Equal(Silence(Latency), resumed[..Latency]);
        Assert.Equal(Enumerable.Range(0, Ramp).Select(j => 0.5f * ((float)(j + 1) / Ramp)), resumed[Latency..(Latency + Ramp)]);
        Assert.Equal(0.5f, resumed[^1]);
    }

    [Fact]
    public void A_gap_shorter_than_the_delay_still_fades_out_the_tail_and_fades_in_the_new_audio()
    {
        _renderer.BeginGeneration(1);
        _renderer.PublishStart(1, 0, 0);
        WriteConstant(2000, 0.5f);
        _renderer.Playing = true;
        var output = new List<float>(Pull(2000 + 50)); // 50 frames into the silence, the tail is still leaving

        WriteConstant(Prefill + 2000, 0.5f);
        output.AddRange(Pull(1500));

        var largestStep = output.Zip(output.Skip(1), (a, b) => Math.Abs(b - a)).Max();
        Assert.True(largestStep <= 0.5f / Ramp * 1.001f, largestStep.ToString());
        Assert.Equal(0.5f, output[^1]);
    }

    [Fact]
    public void A_new_generation_is_waited_for_in_silence_without_counting_an_underrun()
    {
        Start(100);

        Assert.Equal(Silence(500), Pull(500)); // under the prefill, and no end known
        Assert.Equal((1L, 0L), _renderer.Position);
        Assert.Equal(0, _renderer.UnderrunFrames);

        Write(Prefill, 100);
        Assert.Equal(Sample(0) * FadeIn(0), Pull(1000)[Latency]);
    }

    [Fact]
    public void A_seek_fades_the_old_audio_out_then_drops_it_resets_processors_and_fades_the_new_audio_in()
    {
        var processor = new SpyProcessor();
        _pipeline.Register(AudioPipelineStage.Character, processor);
        Start(6000);
        Pull(1000); // audio leaving by now: frames 0 to 759
        var resetsBefore = processor.Resets;

        _renderer.BeginGeneration(2);
        var fading = Pull(300);

        Assert.Equal(FadedOut(760), fading[..Ramp]);
        Assert.All(fading[Ramp..], x => Assert.Equal(0, x));
        Assert.Equal((1L, 1240L), _renderer.Position);
        Assert.True(_renderer.IsSilent); // the start of the new generation is not known yet

        _renderer.PublishStart(2, _ring.WritePosition, 90000);
        Write(2000, 90000);
        var after = Pull(1000);

        Assert.Equal(resetsBefore + 1, processor.Resets);
        Assert.Equal(Silence(Latency), after[..Latency]);
        Assert.Equal(Faded(90000, Ramp), after[Latency..(Latency + Ramp)]);
        Assert.Equal(Plain(90000 + Ramp, 1000 - Latency - Ramp), after[(Latency + Ramp)..]);
        Assert.Equal((2L, 91000L), _renderer.Position);
        Assert.Equal(0, _renderer.UnderrunEvents);
    }

    [Fact]
    public void A_seek_never_makes_the_output_jump_and_none_of_the_old_audio_comes_after_the_new()
    {
        _renderer.BeginGeneration(1);
        _renderer.PublishStart(1, 0, 0);
        WriteConstant(6000, 0.5f);
        _renderer.Playing = true;
        var output = new List<float>(Pull(2000));

        _renderer.BeginGeneration(2);
        _renderer.PublishStart(2, _ring.WritePosition, 0); // already there: the old audio is still fading
        WriteConstant(4000, 0.25f); // what is left of the old audio takes the rest of the ring
        output.AddRange(Pull(3000, 2)); // the first call fades out, the second takes up the new generation

        var largestStep = output.Zip(output.Skip(1), (a, b) => Math.Abs(b - a)).Max();
        Assert.True(largestStep <= 0.5f / Ramp * 1.001f, largestStep.ToString());
        Assert.All(output.Skip(2000 + Ramp), x => Assert.True(x <= 0.25f, x.ToString())); // nothing of the old audio after its fade
        Assert.Equal(0.25f, output[^1]);
    }

    [Fact]
    public void A_seek_while_paused_moves_the_position_without_playing()
    {
        Start(3000);
        Pull(500);
        _renderer.Playing = false;
        Pull(300); // the fade-out

        _renderer.BeginGeneration(2);
        _renderer.PublishStart(2, _ring.WritePosition, 12345);
        Write(2000, 12345);

        Assert.Equal(Silence(100), Pull(100));
        Assert.Equal((2L, 12345L), _renderer.Position);
        _renderer.Playing = true;
        Assert.Equal(Sample(12345) * FadeIn(0), Pull(1000)[Latency]);
    }

    [Fact]
    public void The_end_is_reported_after_the_last_audio_has_left_the_safety_stage_and_not_before()
    {
        Start(1000);
        _renderer.PublishEnd(1, _ring.WritePosition);

        var output = new List<float>();
        var reported = -1;
        for (var i = 0; i < 20 && reported < 0; i++)
        {
            output.AddRange(Pull(100));
            if (_renderer.EndedGeneration == 1)
                reported = output.Count;
        }

        Assert.True(reported >= 1000 + Latency - 1, reported.ToString()); // not before the tail came out
        Assert.True(reported <= 1000 + Latency + 100, reported.ToString());
        Assert.Equal(Faded(0, Ramp), output.Skip(Latency).Take(Ramp));
        Assert.Equal(Plain(Ramp, 1000 - Ramp), output.Skip(Latency + Ramp).Take(1000 - Ramp)); // no fade at the end
        Assert.All(output.Skip(Latency + 1000), x => Assert.Equal(0, x));
        Assert.Equal(0, _renderer.UnderrunEvents);
        Assert.Equal(1000L, _renderer.Position.Frame);
        Assert.True(_renderer.IsSilent);
    }

    [Fact]
    public void A_stream_shorter_than_the_prefill_still_plays_when_its_end_is_known()
    {
        Start(50);
        _renderer.PublishEnd(1, _ring.WritePosition);

        var output = Pull(1000);

        Assert.Equal(Faded(0, 50), output.Skip(Latency).Take(50));
        Assert.Equal(1L, _renderer.EndedGeneration);
        Assert.Equal(0, _renderer.UnderrunEvents);
    }

    [Fact]
    public void An_empty_stream_ends_and_a_new_generation_after_the_end_plays_again()
    {
        Start(0);
        _renderer.PublishEnd(1, _ring.WritePosition);
        Pull(1000);
        Assert.Equal(1L, _renderer.EndedGeneration);
        Assert.Equal(Silence(100), Pull(100));

        Start(2000, generation: 2, sourceFrame: 0);

        Assert.Equal(Sample(0) * FadeIn(0), Pull(1000)[Latency]);
        Assert.Equal(1L, _renderer.EndedGeneration);
    }

    [Fact]
    public void A_part_of_a_frame_at_the_end_of_the_buffer_is_left_silent_and_a_failure_is_recorded_not_thrown()
    {
        var stereo = new AudioRenderer(new PcmRingBuffer(2, 100), new AudioPipeline(TestAudio.Stereo, Block), new OutputSafetyStage(TestAudio.Stereo), TestAudio.Stereo, Block, 0);
        var odd = TestAudio.Filled(7, 1);

        stereo.Render(odd);

        Assert.Equal(0, odd[6]);

        var broken = new AudioRenderer(new PcmRingBuffer(1, 100), _pipeline, new OutputSafetyStage(new AudioFormat(48000, 1)), new AudioFormat(48000, 1), Block, 0);
        broken.BeginGeneration(1);
        broken.PublishStart(1, 0, 0);
        broken.Playing = true;
        _pipeline.Dispose();
        var block = TestAudio.Filled(10, 1);

        broken.Render(block); // the pipeline is gone, but rendering must not throw
        Assert.Equal(0, block.Sum());
    }

    [Fact]
    public void Rendering_steadily_allocates_nothing()
    {
        _pipeline.Register(AudioPipelineStage.PostProcessing, new Processors.GainProcessor(0.5f));
        Start(0);
        var block = new float[700];
        var chunk = Plain(0, 700).ToArray();
        for (var i = 0; i < 20; i++)
        {
            _ring.Write(chunk);
            _renderer.Render(block);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 2000; i++)
        {
            _ring.Write(chunk);
            _renderer.Render(block);
            _ = _renderer.Position;
            if (i % 500 == 0)
            {
                _renderer.Playing = false; // fades allocate nothing either
                _renderer.Render(block);
                _renderer.Playing = true;
            }
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public async Task A_decoder_thread_feeding_a_rendering_thread_loses_and_repeats_nothing_whatever_the_underruns()
    {
        const int total = 400_000;
        var cancellation = TestContext.Current.CancellationToken;
        _renderer.BeginGeneration(1);
        _renderer.PublishStart(1, 0, 0);
        _renderer.Playing = true;

        var decoder = Task.Run(() =>
        {
            var random = new Random(3);
            for (var next = 0; next < total;)
            {
                cancellation.ThrowIfCancellationRequested();
                var wanted = Math.Min(random.Next(1, 700), total - next);
                var block = Plain(next, wanted).ToArray();
                var done = 0;
                while (done < wanted)
                {
                    done += _ring.Write(block.AsSpan(done));
                    if (done < wanted)
                        Thread.Yield();
                }

                next += wanted;
                if (random.Next(20) == 0)
                    Thread.Sleep(1);
            }

            _renderer.PublishEnd(1, _ring.WritePosition);
        }, cancellation);

        // Fades change what is heard but not what the pipeline is given, so a tap sees every frame exactly once.
        var tapped = new List<float>();
        _pipeline.RegisterTap(AudioPipelineStage.Input, (ReadOnlySpan<float> s, in AudioProcessingContext _) => tapped.AddRange(s));
        var heard = new List<float>();
        var random = new Random(4);
        while (_renderer.EndedGeneration != 1)
        {
            cancellation.ThrowIfCancellationRequested();
            var block = new float[random.Next(1, 1500)];
            _renderer.Render(block);
            heard.AddRange(block);
        }

        await decoder;

        Assert.Equal(Plain(0, total), tapped);
        Assert.All(heard, x => Assert.InRange(x, 0, 1));
        Assert.Contains(heard, x => x > 0);
    }
}
