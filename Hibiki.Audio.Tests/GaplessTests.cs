using System.Diagnostics;
using Hibiki.Audio.Backends;

namespace Hibiki.Audio.Tests;

/// <summary>
/// Sources made by <see cref="Part"/> are stretches of one long sine, so two that follow on from each other must come
/// out as that sine, unbroken.
/// </summary>
public sealed class GaplessTests : IAsyncLifetime
{
    private const int Rate = 48000;
    private const double Frequency = 437;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly VirtualOutputBackend _backend = new();
    private readonly List<string> _events = [];
    private readonly List<AudioSource> _advancedTo = [];
    private readonly List<Exception> _errors = [];
    private readonly List<PartDecoder> _decoders = [];
    private AudioEngine _engine = null!;

    public ValueTask InitializeAsync()
    {
        _engine = new AudioEngineBuilder().UseOutput(_backend).Build();
        _engine.Ended += (_, _) => Record("Ended");
        _engine.Advanced += (_, e) =>
        {
            lock (_events)
                _advancedTo.Add(e.Source);

            Record("Advanced");
        };
        _engine.Error += (_, e) =>
        {
            lock (_events)
                _errors.Add(e.Exception);
        };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _engine.DisposeAsync();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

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

    private AudioSource[] AdvancedTo()
    {
        lock (_events)
            return [.. _advancedTo];
    }

    private Exception[] Errors()
    {
        lock (_events)
            return [.. _errors];
    }

    private PartDecoder[] Decoders()
    {
        lock (_decoders)
            return [.. _decoders];
    }

    private AudioSource Part(long from, long length, bool canSeek = true) => AudioSource.FromDecoder(format =>
    {
        var decoder = new PartDecoder(format, from, length, canSeek);
        lock (_decoders)
            _decoders.Add(decoder);

        return decoder;
    });

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < Timeout, $"Timed out waiting for {what}.");
            await Task.Delay(5, Token);
        }
    }

    private Task Ends() => Eventually(() => Events().EndsWith("Ended", StringComparison.Ordinal), $"the end ({Events()})");

    /// <summary>
    /// The output, from a few milliseconds in (past the fade), is the sine from its frame <paramref name="from"/> up to
    /// <paramref name="to"/>.
    /// </summary>
    private void AssertUnbroken(long from, long to) =>
        AssertOutput(from, to, frame => ToneDecoder.Sample(frame, Frequency, Rate));

    /// <summary>The same for any signal: <paramref name="signal"/> says what each frame is.</summary>
    private void AssertOutput(long from, long to, Func<long, float> signal)
    {
        var samples = _backend.Device!.Captured();
        var left = new float[samples.Length / 2];
        for (var i = 0; i < left.Length; i++)
            left[i] = samples[2 * i];

        const int Skip = 600;
        var expected = new float[to - from];
        for (var i = 0; i < expected.Length; i++)
            expected[i] = signal(from + i);

        var start = -1;
        for (var offset = 0; start < 0 && offset + expected.Length <= left.Length; offset++)
        {
            var i = Skip;
            while (i < Skip + 400 && Math.Abs(left[offset + i] - expected[i]) < 1e-4)
                i++;

            if (i == Skip + 400)
                start = offset;
        }

        Assert.True(start >= 0, "The output does not hold the expected audio.");
        for (var i = Skip; i < expected.Length; i++)
            Assert.True(Math.Abs(left[start + i] - expected[i]) < 1e-4, $"The output breaks off at frame {from + i}.");
    }

    [Theory]
    [InlineData(4000)] // all decoded before playing starts
    [InlineData(100_000)] // joined while playing
    public async Task The_next_source_follows_without_a_gap(int length)
    {
        var second = Part(length, 6000);
        await _engine.OpenAsync(Part(0, length), Token);
        await _engine.SetNextAsync(second, Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(0, length + 6000);
        Assert.Equal("Advanced, Ended", Events());
        Assert.Same(second, Assert.Single(AdvancedTo()));
        Assert.Equal(TimeSpan.FromSeconds(6000.0 / Rate), _engine.Duration);
        Assert.Equal(_engine.Duration, _engine.Position);
        Assert.Empty(Errors());
    }

    [Fact]
    public async Task Each_source_keeps_its_own_gain_through_the_change()
    {
        var first = Part(0, 4000);
        var second = Part(4000, 6000);
        first.Gain = 0.5f;
        second.Gain = 1.5f;

        await _engine.OpenAsync(first, Token);
        await _engine.SetNextAsync(second, Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertOutput(0, 10_000, frame => ToneDecoder.Sample(frame, Frequency, Rate) * (frame < 4000 ? 0.5f : 1.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => first.Gain = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => first.Gain = float.NaN);
    }

    [Fact]
    public async Task One_source_after_another_can_be_set_from_the_event()
    {
        // Long enough that a busy machine still sets each next one in time.
        const int length = 100_000;
        var left = 4;
        _engine.Advanced += (_, _) =>
        {
            // Not awaited: after a failed test it throws, which from an async void handler ends the whole run.
            if (--left > 0)
                _ = _engine.SetNextAsync(Part((5 - left) * length, length));
        };
        await _engine.OpenAsync(Part(0, length), Token);
        await _engine.SetNextAsync(Part(length, length), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(0, 5 * length);
        Assert.Equal("Advanced, Advanced, Advanced, Advanced, Ended", Events());
        await Eventually(() => Decoders().Count(decoder => decoder.Disposed) == 4, "the finished sources to close");
    }

    [Fact]
    public async Task A_source_set_when_the_end_is_already_decoded_still_follows_without_a_gap()
    {
        await _engine.OpenAsync(Part(0, 4000), Token);
        await Eventually(() => _engine.DecodedPosition == _engine.Duration, "decoding to finish");
        await Task.Delay(20, Token);
        await _engine.SetNextAsync(Part(4000, 6000), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(0, 10_000);
        Assert.Equal("Advanced, Ended", Events());
    }

    [Fact]
    public async Task A_source_set_after_the_end_starts_at_once()
    {
        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        var second = Part(0, 100_000);
        await _engine.SetNextAsync(second, Token);

        Assert.Equal(AudioEngineState.Playing, _engine.State);
        await Eventually(() => Events() == "Ended, Advanced, Ended", $"the second to play ({Events()})");
        Assert.Same(second, Assert.Single(AdvancedTo()));
    }

    [Fact]
    public async Task Seeking_works_in_the_current_source_after_decoding_has_run_on_into_the_next()
    {
        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.SetNextAsync(Part(4000, 6000), Token);
        await Eventually(() => Decoders()[1].Frame > 0, "the next to be decoded");

        await _engine.SeekAsync(TimeSpan.FromSeconds(1000.0 / Rate), Token);
        Assert.Equal(TimeSpan.FromSeconds(4000.0 / Rate), _engine.Duration);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(1000, 10_000);
        Assert.Equal("Advanced, Ended", Events());
    }

    [Fact]
    public async Task Stopping_keeps_the_next_source()
    {
        await _engine.OpenAsync(Part(0, 200_000), Token);
        await _engine.SetNextAsync(Part(200_000, 4000), Token);
        await _engine.PlayAsync(Token);
        await Eventually(() => _engine.Position > TimeSpan.FromSeconds(0.2), "playback to get going");
        await _engine.StopAsync(Token);
        await _engine.PlayAsync(Token);
        await Ends();

        Assert.Equal("Advanced, Ended", Events());
    }

    [Fact]
    public async Task The_next_source_can_be_replaced_even_when_it_is_already_decoded()
    {
        var replacement = Part(4000, 6000);
        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.SetNextAsync(Part(100_000, 6000), Token);
        await Eventually(() => Decoders()[1].Frame > 0, "the first choice to be decoded");
        await _engine.SetNextAsync(replacement, Token);

        Assert.True(Decoders()[1].Disposed);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(0, 10_000);
        Assert.Same(replacement, Assert.Single(AdvancedTo()));
        Assert.Equal(TimeSpan.FromSeconds(6000.0 / Rate), _engine.RenderedPosition); // counted from where it starts
    }

    [Fact]
    public async Task The_next_source_can_be_taken_back_even_when_it_is_already_decoded()
    {
        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.SetNextAsync(Part(4000, 6000), Token);
        await Eventually(() => Decoders()[1].Frame > 0, "the next to be decoded");
        await _engine.SetNextAsync(null, Token);

        Assert.True(Decoders()[1].Disposed);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(0, 4000);
        Assert.Equal("Ended", Events());
    }

    [Fact]
    public async Task Opening_or_closing_drops_the_next_source()
    {
        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.SetNextAsync(Part(4000, 4000), Token);
        await _engine.OpenAsync(Part(0, 4000), Token);
        Assert.True(Decoders()[1].Disposed);
        await _engine.PlayAsync(Token);
        await Ends();
        Assert.Equal("Ended", Events());

        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.SetNextAsync(Part(4000, 4000), Token);
        await _engine.CloseAsync(Token);
        Assert.All(Decoders(), decoder => Assert.True(decoder.Disposed));
    }

    [Fact]
    public async Task A_next_source_needs_something_open()
    {
        var stream = new MemoryStream([1, 2, 3]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _engine.SetNextAsync(AudioSource.FromStream(stream), Token));

        Assert.False(stream.CanRead);
    }

    [Fact]
    public async Task A_next_source_that_cannot_be_opened_throws_and_leaves_the_one_set_before()
    {
        var second = Part(4000, 4000);
        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.SetNextAsync(second, Token);

        await Assert.ThrowsAsync<IOException>(
            () => _engine.SetNextAsync(AudioSource.FromDecoder(_ => throw new IOException("no such file")), Token));

        await _engine.PlayAsync(Token);
        await Ends();
        Assert.Same(second, Assert.Single(AdvancedTo()));
    }

    [Fact]
    public async Task Opening_a_slow_next_source_holds_up_nothing_and_a_later_call_overtakes_it()
    {
        using var gate = new ManualResetEventSlim();
        PartDecoder? slow = null;
        await _engine.OpenAsync(Part(0, 1_000_000), Token);
        await _engine.PlayAsync(Token);
        var waiting = _engine.SetNextAsync(
            AudioSource.FromDecoder(format =>
            {
                gate.Wait(Timeout);
                return slow = new PartDecoder(format, 0, 100, canSeek: true);
            }),
            Token);

        await _engine.PauseAsync(Token);
        await _engine.SetNextAsync(Part(0, 100), Token);
        gate.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.True(slow!.Disposed);
    }

    [Fact]
    public async Task A_next_source_that_gives_no_audio_is_reported_and_the_current_one_just_ends()
    {
        await _engine.OpenAsync(Part(0, 4000), Token);
        await _engine.SetNextAsync(Part(0, 0), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        Assert.Equal("Ended", Events());
        await Eventually(() => Errors().Length == 1, "the report");
        Assert.Equal(AudioEngineState.Ended, _engine.State);
    }

    [Fact]
    public async Task Positions_stay_in_each_source_s_own_time_at_another_speed()
    {
        _engine.Speed = 1.5;
        await _engine.OpenAsync(Part(0, 100_000), Token);
        await _engine.SetNextAsync(Part(100_000, 1_000_000), Token);
        await _engine.PlayAsync(Token);
        await Eventually(() => AdvancedTo().Length == 1, "the next to be reached");
        await _engine.PauseAsync(Token);

        var rendered = _engine.RenderedPosition;
        Assert.InRange(rendered, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.True(_engine.Position <= rendered);
    }

    private static TimeSpan Frames(long frames) => TimeSpan.FromSeconds((double)frames / Rate);

    /// <summary>
    /// The first part, from 0, fading at equal power into the second, which starts at the sine's frame
    /// <paramref name="from"/>, over the first's last <paramref name="overlap"/> frames.
    /// </summary>
    private static Func<long, float> Faded(long first, long from, long overlap, float firstGain = 1, float secondGain = 1) =>
        frame =>
        {
            var into = frame - (first - overlap);
            var old = frame < first ? ToneDecoder.Sample(frame, Frequency, Rate) * firstGain : 0;
            if (into < 0)
                return old;

            var next = ToneDecoder.Sample(from + into, Frequency, Rate) * secondGain;
            if (into >= overlap)
                return next;

            var (rise, fall) = Math.SinCos((double)into / overlap * (Math.PI / 2));
            return (float)(next * rise + old * fall);
        };

    // The first source is longer than the ring, so that the next is set before its fade is due.
    [Theory]
    [InlineData(40_000, 20_000, 4800, 4800)]
    [InlineData(100_000, 60_000, 24_000, 24_000)] // longer than the ring
    [InlineData(40_000, 6000, 4800, 3000)] // no more than half of the shorter one
    public async Task The_next_source_fades_in_over_the_end(int first, int second, int asked, int overlap)
    {
        var outgoing = Part(0, first);
        var incoming = Part(200_000, second);
        outgoing.Gain = 0.5f;
        incoming.Gain = 0.8f;

        await _engine.OpenAsync(outgoing, Token);
        await _engine.SetNextAsync(incoming, Frames(asked), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertOutput(0, first - overlap + second, Faded(first, 200_000, overlap, 0.5f, 0.8f));
        Assert.Equal("Advanced, Ended", Events());
        Assert.Same(incoming, Assert.Single(AdvancedTo()));
        Assert.Equal(Frames(second), _engine.RenderedPosition); // counted from where the fade began
        Assert.Empty(Errors());
    }

    [Fact]
    public async Task One_fade_after_another_can_be_set_from_the_event()
    {
        var third = Part(400_000, 100_000);
        _engine.Advanced += (_, e) =>
        {
            if (!ReferenceEquals(e.Source, third))
                _ = _engine.SetNextAsync(third, Frames(4800), Token);
        };

        await _engine.OpenAsync(Part(0, 100_000), Token);
        await _engine.SetNextAsync(Part(200_000, 100_000), Frames(4800), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        // The second begins at 95200 and the third at 95200 more.
        var firstTwo = Faded(100_000, 200_000, 4800);
        AssertOutput(0, 290_400, frame => frame < 190_400
            ? firstTwo(frame)
            : frame < 195_200
                ? SecondIntoThird(frame - 95_200)
                : ToneDecoder.Sample(400_000 + frame - 190_400, Frequency, Rate));
        Assert.Equal("Advanced, Advanced, Ended", Events());
        Assert.Empty(Errors());

        // Frames of the second source here, its last 4800 under the third's first.
        float SecondIntoThird(long frame)
        {
            var (rise, fall) = Math.SinCos((double)(frame - 95_200) / 4800 * (Math.PI / 2));
            return (float)(ToneDecoder.Sample(400_000 + frame - 95_200, Frequency, Rate) * rise
                + ToneDecoder.Sample(200_000 + frame, Frequency, Rate) * fall);
        }
    }

    [Fact]
    public async Task A_fade_asked_for_late_is_over_what_is_left()
    {
        await _engine.OpenAsync(Part(0, 40_000), Token);
        await Eventually(() => Decoders()[0].Frame > 20_000, "decoding to pass where the fade would start");
        await Task.Delay(50, Token); // until the ring is full
        var left = 40_000 - (int)Math.Round(_engine.DecodedPosition.TotalSeconds * Rate);
        Assert.InRange(left, 1, 19_999);

        await _engine.SetNextAsync(Part(200_000, 40_000), Frames(20_000), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertOutput(0, 80_000 - left, Faded(40_000, 200_000, left));
    }

    // 60000 frames with 20000 of the next fading in over the last 4800, decoded from 45000 on and not yet played.
    private async Task FadeDecodedAndWaiting()
    {
        await _engine.OpenAsync(Part(0, 60_000), Token);
        await _engine.SetNextAsync(Part(200_000, 20_000), Frames(4800), Token);
        await _engine.SeekAsync(Frames(45_000), Token);
        await Eventually(() => Decoders()[1].Frame >= 4800, "the fade to be decoded");
    }

    [Fact]
    public async Task A_source_taken_back_after_its_fade_was_decoded_leaves_the_current_one_whole()
    {
        await FadeDecodedAndWaiting();
        await _engine.SetNextAsync(null, Token);

        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(45_000, 60_000);
        Assert.Equal("Ended", Events());
        Assert.True(Decoders()[1].Disposed);
    }

    [Fact]
    public async Task Seeking_before_the_fade_is_heard_fades_again_from_there()
    {
        await FadeDecodedAndWaiting();

        await _engine.SeekAsync(Frames(41_000), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertOutput(41_000, 75_200, Faded(60_000, 200_000, 4800));
        Assert.Equal("Advanced, Ended", Events());
    }

    [Fact]
    public async Task Seeking_during_the_fade_goes_to_the_new_source_and_lets_the_old_one_go()
    {
        await _engine.OpenAsync(Part(0, 200_000), Token);
        await _engine.SetNextAsync(Part(0, 300_000), Frames(96_000), Token);
        await _engine.PlayAsync(Token);
        await Eventually(() => Events() == "Advanced", "the fade to begin");

        await _engine.SeekAsync(Frames(150_000), Token);

        Assert.Equal(Frames(300_000), _engine.Duration);
        await Eventually(() => Decoders()[0].Disposed, "the old source to be let go");
        await Ends();
        Assert.Equal("Advanced, Ended", Events());
        Assert.Equal(Frames(300_000), _engine.RenderedPosition);
        Assert.Empty(Errors());
    }

    [Fact]
    public async Task A_source_that_cannot_seek_is_followed_without_a_fade()
    {
        await _engine.OpenAsync(Part(0, 40_000, canSeek: false), Token);
        await _engine.SetNextAsync(Part(40_000, 6000), Frames(2000), Token);
        await _engine.PlayAsync(Token);
        await Ends();

        AssertUnbroken(0, 46_000);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    public async Task A_fade_outside_the_range_is_refused(int seconds)
    {
        await _engine.OpenAsync(Part(0, 4000), Token);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _engine.SetNextAsync(Part(0, 4000), TimeSpan.FromSeconds(seconds), Token));
    }

    [Fact]
    public async Task Changing_and_seeking_all_the_while_never_goes_wrong()
    {
        var random = new Random(1);
        await _engine.OpenAsync(Part(0, 20_000), Token);
        await _engine.PlayAsync(Token);

        for (var i = 0; i < 300; i++)
        {
            switch (random.Next(5))
            {
                case 0:
                    await _engine.SetNextAsync(null, Token);
                    break;
                case 1:
                    await _engine.SeekAsync(TimeSpan.FromSeconds(random.NextDouble() * 0.5), Token);
                    break;
                case 2:
                    await _engine.PlayAsync(Token);
                    break;
                default:
                    var fade = Frames(random.Next(3) * 4000); // none, short or long
                    await _engine.SetNextAsync(Part(0, random.Next(1, 30_000)), fade, Token);
                    break;
            }

            await Task.Delay(random.Next(4), Token);
        }

        await _engine.CloseAsync(Token);

        Assert.Empty(Errors());
        Assert.All(Decoders(), decoder => Assert.True(decoder.Disposed));
    }

    /// <summary>Frames <c>from</c> to <c>from + length</c> of the sine, as a source of its own.</summary>
    private sealed class PartDecoder(AudioFormat format, long from, long length, bool canSeek) : IAudioDecoder
    {
        private long _frame;
        private volatile bool _disposed;

        public bool Disposed => _disposed;

        public long Frame => Interlocked.Read(ref _frame);

        public AudioSourceInfo Info { get; } = new("part", format.SampleRate, format.Channels);

        public long? Length => length;

        public bool CanSeek => canSeek;

        public int Read(Span<float> destination)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var frames = (int)Math.Min(destination.Length / format.Channels, Math.Max(0, length - _frame));
            for (var i = 0; i < frames; i++)
            {
                destination.Slice(i * format.Channels, format.Channels)
                    .Fill(ToneDecoder.Sample(from + _frame + i, Frequency, format.SampleRate));
            }

            Interlocked.Add(ref _frame, frames);
            return frames;
        }

        public void Seek(long frame) => Interlocked.Exchange(ref _frame, frame);

        public void Dispose() => _disposed = true;
    }
}
