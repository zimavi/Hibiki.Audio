using Hibiki.Audio.Buffering;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Rendering;

namespace Hibiki.Audio.Tests;

public class AudioRendererTests
{
    private const int Latency = 240; // the safety stage's delay at 48 kHz
    private const int Block = 512;
    private const int Prefill = 200;

    private readonly PcmRingBuffer _ring = new(1, 8192);
    private readonly AudioPipeline _pipeline = new(new AudioFormat(48000, 1), Block);
    private readonly AudioRenderer _renderer;
    private long _written;

    public AudioRendererTests()
    {
        _renderer = new AudioRenderer(_ring, _pipeline, new OutputSafetyStage(new AudioFormat(48000, 1)), new AudioFormat(48000, 1), Block, Prefill);
    }

    /// <summary>Source frame <paramref name="frame"/> as a sample: never zero, unique, and below 1 for 900,000 frames.</summary>
    private static float Sample(long frame) => (frame + 1) * 1e-6f;

    /// <summary>Starts generation 1 at source frame 0 and writes this many frames.</summary>
    private void Start(int frames, long generation = 1, long sourceFrame = 0, bool play = true)
    {
        _renderer.BeginGeneration(generation);
        _renderer.PublishStart(generation, _ring.WritePosition, sourceFrame);
        Write(frames, sourceFrame);
        _renderer.Playing = play;
    }

    private void Write(int frames, long sourceFrame)
    {
        var samples = Enumerable.Range(0, frames).Select(i => Sample(sourceFrame + i)).ToArray();
        Assert.Equal(frames, _ring.Write(samples));
        _written += frames;
    }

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

    [Fact]
    public void Nothing_loaded_plays_silence_and_leaves_the_ring_alone()
    {
        Write(1000, 0);

        Assert.Equal(Silence(600), Pull(300, 2));
        Assert.Equal((0L, 0L, 1000), (_renderer.Generation, _ring.ReadPosition, _ring.AvailableFrames));
    }

    [Fact]
    public void Audio_comes_out_in_order_after_the_safety_stage_delay()
    {
        Start(2000);

        var output = Pull(1000, 2);

        Assert.Equal(Silence(Latency), output[..Latency]);
        Assert.Equal(Enumerable.Range(0, 2000 - Latency).Select(i => Sample(i)), output[Latency..]);
        Assert.Equal((1L, 2000L), _renderer.Position);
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

        Assert.Equal(Enumerable.Range(0, 5000 - Latency).Select(i => Sample(i)), output[Latency..]);
    }

    [Fact]
    public void The_pipeline_gets_blocks_no_larger_than_the_maximum_with_their_place_in_the_source()
    {
        var seen = new List<(int Frames, long Position, long Generation, bool Discontinuity)>();
        _pipeline.Register(AudioPipelineStage.Input, (Span<float> s, in AudioProcessingContext c) =>
            seen.Add((c.FrameCount, c.FramePosition, c.StreamGeneration, c.IsDiscontinuity)));
        Start(2000, sourceFrame: 7000);

        Pull(1300);

        Assert.Equal(
            [(512, 7000L, 1L, true), (512, 7512L, 1L, false), (276, 8024L, 1L, false)],
            seen);
    }

    [Fact]
    public void Pausing_plays_silence_without_using_up_the_ring_and_resuming_loses_nothing()
    {
        Start(3000);
        var first = Pull(700);

        _renderer.Playing = false;
        var paused = Pull(700, 3);
        var held = _renderer.Position;
        _renderer.Playing = true;
        var rest = Pull(1000);

        Assert.Equal(Silence(2100), paused);
        Assert.Equal((1L, 700L), held);
        float[] heard = [.. first, .. rest];
        Assert.Equal(Enumerable.Range(0, 1700 - Latency).Select(i => Sample(i)), heard[Latency..]);
    }

    [Fact]
    public void A_ring_that_runs_dry_plays_silence_waits_for_the_prefill_and_reports_the_discontinuity()
    {
        var seen = new List<(int Frames, bool Discontinuity)>();
        _pipeline.Register(AudioPipelineStage.Input, (Span<float> s, in AudioProcessingContext c) => seen.Add((c.FrameCount, c.IsDiscontinuity)));
        Start(300);

        var dry = Pull(1000);

        Assert.Equal(Enumerable.Range(0, 300).Select(i => Sample(i)), dry[Latency..(Latency + 300)]);
        Assert.All(dry[(Latency + 300)..], x => Assert.Equal(0, x)); // the tail comes out of the safety stage, then silence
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
        Assert.Equal(Enumerable.Range(300, 1000 - Latency).Select(i => Sample(i)), resumed[Latency..]);
    }

    [Fact]
    public void A_new_generation_is_waited_for_in_silence_without_counting_an_underrun()
    {
        Start(100);

        Assert.Equal(Silence(500), Pull(500)); // under the prefill, and no end known
        Assert.Equal((1L, 0L), _renderer.Position);
        Assert.Equal(0, _renderer.UnderrunFrames);

        Write(Prefill, 100);
        Assert.Equal(Sample(0), Pull(1000)[Latency]);
    }

    [Fact]
    public void A_seek_drops_the_old_audio_resets_processors_and_continues_from_the_new_position()
    {
        var processor = new SpyProcessor();
        _pipeline.Register(AudioPipelineStage.Character, processor);
        Start(6000);
        Pull(1000);
        var resetsBefore = processor.Resets;

        _renderer.BeginGeneration(2);
        var before = Pull(300);
        Assert.Equal(Silence(300), before); // old audio is gone as soon as the change is seen, and the new start is not yet known
        Assert.Equal((1L, 1000L), _renderer.Position);

        _renderer.PublishStart(2, _ring.WritePosition, 90000);
        Write(2000, 90000);
        var after = Pull(1000);

        Assert.Equal(resetsBefore + 1, processor.Resets);
        Assert.Equal(Silence(Latency), after[..Latency]);
        Assert.Equal(Enumerable.Range(90000, 1000 - Latency).Select(i => Sample(i)), after[Latency..]);
        Assert.Equal((2L, 91000L), _renderer.Position);
        Assert.Equal(0, _renderer.UnderrunEvents);
    }

    [Fact]
    public void A_seek_while_paused_moves_the_position_without_playing()
    {
        Start(3000);
        Pull(500);
        _renderer.Playing = false;

        _renderer.BeginGeneration(2);
        _renderer.PublishStart(2, _ring.WritePosition, 12345);
        Write(2000, 12345);

        Assert.Equal(Silence(100), Pull(100));
        Assert.Equal((2L, 12345L), _renderer.Position);
        _renderer.Playing = true;
        Assert.Equal(Sample(12345), Pull(1000)[Latency]);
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
        Assert.Equal(Enumerable.Range(0, 1000).Select(i => Sample(i)), output.Skip(Latency).Take(1000));
        Assert.All(output.Skip(Latency + 1000), x => Assert.Equal(0, x));
        Assert.Equal(0, _renderer.UnderrunEvents);
        Assert.Equal(1000L, _renderer.Position.Frame);
    }

    [Fact]
    public void A_stream_shorter_than_the_prefill_still_plays_when_its_end_is_known()
    {
        Start(50);
        _renderer.PublishEnd(1, _ring.WritePosition);

        var output = Pull(1000);

        Assert.Equal(Enumerable.Range(0, 50).Select(i => Sample(i)), output.Skip(Latency).Take(50));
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

        Assert.Equal(Sample(0), Pull(1000)[Latency]);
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
        var chunk = Enumerable.Range(0, 700).Select(i => Sample(i)).ToArray();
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
                var block = Enumerable.Range(next, wanted).Select(i => Sample(i)).ToArray();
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

        var heard = new List<float>();
        var random = new Random(4);
        while (_renderer.EndedGeneration != 1)
        {
            cancellation.ThrowIfCancellationRequested();
            var block = new float[random.Next(1, 1500)];
            _renderer.Render(block);
            heard.AddRange(block.Where(x => x != 0));
        }

        await decoder;

        Assert.Equal(Enumerable.Range(0, total).Select(i => Sample(i)), heard);
    }
}
