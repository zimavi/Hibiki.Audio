using Hibiki.Audio.Backends;

namespace Hibiki.Audio.Tests;

public class AudioSourceTests
{
    private sealed class RecordingBackend : IAudioDecoderBackend
    {
        public AudioSource? Opened { get; private set; }

        public IAudioDecoder Open(AudioSource source, AudioFormat format)
        {
            Opened = source;
            return new ToneDecoder(format);
        }
    }

    [Fact]
    public void A_file_source_remembers_its_path_and_is_opened_by_the_backend()
    {
        var source = AudioSource.FromFile("song.flac");
        var backend = new RecordingBackend();

        using var decoder = source.Open(backend, TestAudio.Stereo);

        Assert.Equal(AudioSourceKind.File, source.Kind);
        Assert.Equal("song.flac", source.Path);
        Assert.Same(source, backend.Opened);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_file_source_needs_a_path(string? path) =>
        Assert.ThrowsAny<ArgumentException>(() => AudioSource.FromFile(path!));

    [Fact]
    public void A_stream_source_remembers_the_stream_and_whether_to_leave_it_open()
    {
        using var stream = new MemoryStream();

        var source = AudioSource.FromStream(stream, leaveOpen: true);

        Assert.Equal(AudioSourceKind.Stream, source.Kind);
        Assert.Same(stream, source.Stream);
        Assert.True(source.LeaveOpen);
        Assert.False(AudioSource.FromStream(stream).LeaveOpen);
    }

    [Fact]
    public void A_stream_source_needs_a_readable_stream()
    {
        Assert.Throws<ArgumentNullException>(() => AudioSource.FromStream(null!));

        using var stream = new MemoryStream();
        stream.Close();
        Assert.Throws<ArgumentException>(() => AudioSource.FromStream(stream));
    }

    [Fact]
    public void A_stream_source_is_opened_once()
    {
        var source = AudioSource.FromStream(new MemoryStream(), leaveOpen: true);
        var backend = new RecordingBackend();

        source.Open(backend, TestAudio.Stereo).Dispose();

        Assert.Throws<InvalidOperationException>(() => source.Open(backend, TestAudio.Stereo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stream_that_does_not_open_is_disposed_unless_left_open(bool leaveOpen)
    {
        await using var engine = new AudioEngineBuilder().UseOutput(new VirtualOutputBackend()).Build(); // no decoder
        var stream = new MemoryStream();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.OpenAsync(AudioSource.FromStream(stream, leaveOpen), TestContext.Current.CancellationToken));

        Assert.Equal(leaveOpen, stream.CanRead);
    }

    [Fact]
    public void A_custom_source_creates_its_decoder_with_the_engine_format_and_skips_the_backend()
    {
        AudioFormat? asked = null;
        var source = AudioSource.FromDecoder(format =>
        {
            asked = format;
            return new ToneDecoder(format);
        });
        var backend = new RecordingBackend();

        using var decoder = source.Open(backend, TestAudio.Stereo);

        Assert.Equal(AudioSourceKind.Decoder, source.Kind);
        Assert.Equal(TestAudio.Stereo, asked);
        Assert.Null(backend.Opened);
        Assert.Equal("test-tone", decoder.Info.Codec);
    }

    [Fact]
    public void A_custom_source_makes_a_new_decoder_each_time()
    {
        var source = AudioSource.FromDecoder(format => new ToneDecoder(format));

        using var first = source.Open(null, TestAudio.Stereo);
        using var second = source.Open(null, TestAudio.Stereo);

        Assert.NotSame(first, second);
    }

    [Fact]
    public void A_custom_source_needs_a_factory() =>
        Assert.Throws<ArgumentNullException>(() => AudioSource.FromDecoder(null!));

    [Fact]
    public void A_file_without_a_decoder_backend_says_so() =>
        Assert.Throws<InvalidOperationException>(() => AudioSource.FromFile("song.flac").Open(null, TestAudio.Stereo));

    [Fact]
    public void The_tone_decoder_reads_to_the_end_and_seeks_exactly()
    {
        using var decoder = new ToneDecoder(TestAudio.Stereo, length: 100);
        var buffer = new float[60 * 2];

        Assert.Equal(60, decoder.Read(buffer));
        Assert.Equal(40, decoder.Read(buffer));
        Assert.Equal(0, decoder.Read(buffer));

        decoder.Seek(10);
        decoder.Read(buffer);
        Assert.Equal(ToneDecoder.Sample(10, 440, 48000), buffer[0]);
        Assert.Equal(ToneDecoder.Sample(10, 440, 48000), buffer[1]);
    }
}
