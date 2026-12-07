using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg;
using Hibiki.Audio.Miniaudio;

namespace Hibiki.Audio.IntegrationTests;

/// <summary>A managed stream gives what the same bytes in a file give.</summary>
public sealed class StreamSourceTests
{
    private static readonly AudioFormat Format = new(44100, 2);

    /// <summary>Gives a few bytes at a time, as a network does; cannot seek unless told; fails past a point.</summary>
    private sealed class TestStream(byte[] bytes, bool canSeek = false, int failAt = int.MaxValue) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public int Reads { get; private set; }

        public Action<int>? Reading { get; init; }

        public bool Disposed { get; private set; }

        public override bool CanRead => !Disposed;

        public override bool CanSeek => canSeek;

        public override bool CanWrite => false;

        public override long Length => canSeek ? _inner.Length : throw new NotSupportedException();

        public override long Position
        {
            get => canSeek ? _inner.Position : throw new NotSupportedException();
            set => _inner.Position = canSeek ? value : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reading?.Invoke(++Reads);
            if (_inner.Position >= failAt)
                throw new TimeoutException("the network is gone");

            return _inner.Read(buffer, offset, (int)Math.Min(Math.Min(count, 1000), failAt - _inner.Position));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    public static TheoryData<string> Fixtures() =>
        new(Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "tone*").Select(Path.GetFileName).Order()!);

    private static string PathOf(string fixture) => Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture);

    private static IAudioDecoder Open(AudioSource source) => FFmpegDecoderBackend.Create().Open(source, Format);

    private static float[] ReadAll(IAudioDecoder decoder)
    {
        var all = new List<float>();
        var buffer = new float[2048];
        for (int frames; (frames = decoder.Read(buffer)) > 0;)
            all.AddRange(buffer.AsSpan(0, frames * 2));

        return [.. all];
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void A_stream_that_can_seek_is_as_good_as_a_file(string fixture)
    {
        using var file = Open(AudioSource.FromFile(PathOf(fixture)));
        using var stream = Open(AudioSource.FromStream(new TestStream(File.ReadAllBytes(PathOf(fixture)), canSeek: true)));

        Assert.Equal(file.Info, stream.Info);
        Assert.Equal(file.Length, stream.Length);
        Assert.True(stream.CanSeek);
        Assert.Equal(ReadAll(file), ReadAll(stream));

        file.Seek(70001);
        stream.Seek(70001);
        Assert.Equal(ReadAll(file), ReadAll(stream));
    }

    // These go back to read the audio.
    private static readonly string[] NeedSeeking = ["tone.m4a", "tone-alac.m4a", "tone.mpc"];

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void A_stream_that_cannot_seek_plays_the_same_audio_once_through(string fixture)
    {
        var source = AudioSource.FromStream(new TestStream(File.ReadAllBytes(PathOf(fixture))));
        if (NeedSeeking.Contains(fixture))
        {
            Assert.Contains("seek", Assert.Throws<IOException>(() => Open(source)).Message);
            return;
        }

        using var file = Open(AudioSource.FromFile(PathOf(fixture)));
        using var stream = Open(source);

        Assert.False(stream.CanSeek);
        Assert.Throws<NotSupportedException>(() => stream.Seek(0));
        Assert.Equal(ReadAll(file), ReadAll(stream));
    }

    [Fact]
    public void A_stream_is_read_from_where_it_is()
    {
        var bytes = File.ReadAllBytes(PathOf("tone.flac"));
        var padded = new MemoryStream([.. new byte[321], .. bytes]) { Position = 321 };

        using var file = Open(AudioSource.FromFile(PathOf("tone.flac")));
        using var stream = Open(AudioSource.FromStream(padded));
        var expected = ReadAll(file);

        Assert.Equal(expected, ReadAll(stream));
        stream.Seek(0); // back to where the audio began, not to the start of the stream
        Assert.Equal(expected, ReadAll(stream));
    }

    [Fact]
    public void The_stream_goes_with_the_decoder_unless_it_is_to_be_left_open()
    {
        var bytes = File.ReadAllBytes(PathOf("tone.flac"));
        var closed = new TestStream(bytes);
        var kept = new TestStream(bytes);

        Open(AudioSource.FromStream(closed)).Dispose();
        Open(AudioSource.FromStream(kept, leaveOpen: true)).Dispose();

        Assert.True(closed.Disposed);
        Assert.False(kept.Disposed);
    }

    // tone.mp3 and tone-vbr.mp3 stand for the two ways of finding a length: told, and read through.
    [Theory]
    [InlineData("tone.flac", false)]
    [InlineData("tone.flac", true)]
    [InlineData("tone.mp3", false)]
    [InlineData("tone-vbr.mp3", true)]
    [InlineData("tone.wav", false)]
    public void A_stream_that_throws_is_a_failure_and_not_the_end(string fixture, bool canSeek)
    {
        var bytes = fixture == "tone.wav" ? Wav() : File.ReadAllBytes(PathOf(fixture));
        var stream = new TestStream(bytes, canSeek, failAt: bytes.Length / 2);

        var failure = Assert.Throws<IOException>(() =>
        {
            using var decoder = Open(AudioSource.FromStream(stream));
            ReadAll(decoder);
        });

        Assert.IsType<TimeoutException>(failure.InnerException);
    }

    // tone-vbr.mp3 is cancelled while it is being read through for its length, the others while being looked at.
    [Theory]
    [InlineData("tone.flac", false, 1)]
    [InlineData("tone-vbr.mp3", true, 1)]
    [InlineData("tone-vbr.mp3", true, 40)]
    [InlineData("tone.ogg", true, 3)]
    public void Cancelling_stops_the_reading(string fixture, bool canSeek, int after)
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new TestStream(File.ReadAllBytes(PathOf(fixture)), canSeek)
        {
            Reading = reads =>
            {
                if (reads == after)
                    cancellation.Cancel();
            },
        };

        Assert.Throws<OperationCanceledException>(
            () => FFmpegDecoderBackend.Create().Open(AudioSource.FromStream(stream), Format, cancellation.Token));

        Assert.Equal(after, stream.Reads);
        Assert.False(stream.Disposed); // the engine's to dispose, not the backend's
    }

    [Fact]
    public async Task The_engine_gives_up_a_slow_open_when_told_to()
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new TestStream(File.ReadAllBytes(PathOf("tone.flac"))) { Reading = _ => cancellation.Cancel() };
        await using var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).UseFFmpeg().Build();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.OpenAsync(AudioSource.FromStream(stream), cancellation.Token));

        Assert.Equal(AudioEngineState.Closed, engine.State);
        Assert.True(stream.Disposed);
    }

    // Uncompressed audio has no packets to be damaged, so a failure taken for the end would go unnoticed.
    private static byte[] Wav()
    {
        var data = new byte[44100 * 4];
        return
        [
            .. "RIFF"u8, .. BitConverter.GetBytes(36 + data.Length), .. "WAVEfmt "u8, .. BitConverter.GetBytes(16),
            1, 0, 2, 0, .. BitConverter.GetBytes(44100), .. BitConverter.GetBytes(44100 * 4), 4, 0, 16, 0,
            .. "data"u8, .. BitConverter.GetBytes(data.Length), .. data,
        ];
    }

    [Fact]
    public async Task The_engine_plays_a_stream_to_its_end_and_then_lets_it_go()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var stream = new TestStream(File.ReadAllBytes(PathOf("tone.ogg")));
        await using var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).UseFFmpeg().Build();
        var ended = new TaskCompletionSource();
        engine.Ended += (_, _) => ended.TrySetResult();

        await engine.OpenAsync(AudioSource.FromStream(stream), cancellation);
        await engine.PlayAsync(cancellation);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellation);

        Assert.False(stream.Disposed);
        await engine.StopAsync(cancellation); // cannot rewind, so it closes
        Assert.Equal(AudioEngineState.Closed, engine.State);
        Assert.True(stream.Disposed);
    }
}
