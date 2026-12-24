using System.Diagnostics;
using Hibiki.Audio.Video;

namespace Hibiki.Audio.IntegrationTests;

/// <summary>
/// The video package over the real native library. The clips are 96x64 at 10 pictures a second; red then blue, with a white
/// square moving along the top so that every picture differs. The short ones are a second long, the long one six seconds with
/// the change at three and a keyframe every three seconds.
/// </summary>
public sealed class VideoTests
{
    private static string Clip(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "video", name);

    private static VideoSource File_(string name) => VideoSource.FromFile(Clip(name));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static VideoInfo? Probe(VideoSource source, CancellationToken? token = null) => VideoProbe.Probe(source, token ?? Cancel);

    private sealed class Clock
    {
        private long _ticks;

        public TimeSpan Now
        {
            get => TimeSpan.FromTicks(Volatile.Read(ref _ticks));
            set => Volatile.Write(ref _ticks, value.Ticks);
        }
    }

    private static VideoDecoder Open(string clip, Clock clock, VideoOptions? options = null)
        => VideoDecoder.Open(File_(clip), () => clock.Now, options, Cancel);

    /// <summary>The next picture, waiting for the decoder thread to have one.</summary>
    private static VideoFrame Next(VideoDecoder decoder)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (decoder.TryGetFrame() is { } frame)
                return frame;

            Thread.Sleep(5);
        }

        throw new TimeoutException("the decoder gave no picture");
    }

    // Away from the square along the top edge.
    private static (byte B, byte G, byte R) Middle(VideoFrame frame)
    {
        var pixels = frame.Pixels;
        var at = (frame.Height * 3 / 4) * frame.Stride + (frame.Width / 2) * 4;
        Assert.Equal(255, pixels[at + 3]);
        return (pixels[at], pixels[at + 1], pixels[at + 2]);
    }

    private static bool IsRed(VideoFrame frame) => Middle(frame) is { R: > 180, B: < 80 };

    private static bool IsBlue(VideoFrame frame) => Middle(frame) is { B: > 180, R: < 80 };

    public static TheoryData<string, string> Codecs => new()
    {
        { "vp8.webm", "vp8" },
        { "vp9.webm", "vp9" },
        { "av1.mkv", "av1" },
        { "theora.ogv", "theora" },
        { "vp9-audio.mp4", "vp9" },
    };

    [Fact]
    public void The_native_library_is_there() => Assert.True(VideoSupport.IsAvailable);

    [Theory]
    [MemberData(nameof(Codecs))]
    public void Probe_describes_the_video(string clip, string codec)
    {
        var info = Probe(File_(clip));

        Assert.NotNull(info);
        Assert.Equal(codec, info.Codec);
        Assert.Equal((96, 64), (info.Width, info.Height));
        Assert.Equal((96, 64), (info.SourceWidth, info.SourceHeight));
        Assert.Equal(10, info.FrameRate, 0.5);
        Assert.InRange(info.Duration!.Value.TotalSeconds, 0.5, 1.5);
        Assert.Equal(1, info.PixelAspect);
        Assert.True(info.CanSeek);
    }

    [Theory]
    [InlineData("cover-art.m4a")] // a cover picture is not video
    [InlineData("h264.mp4")] // no decoder in this build
    [InlineData("../tone.flac")]
    public void Probe_says_null_when_there_is_nothing_to_show(string clip)
        => Assert.Null(Probe(File_(clip)));

    [Fact]
    public void Probe_says_null_for_something_that_is_not_media()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hibiki-video-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "not a video, only words");
        try
        {
            Assert.Null(Probe(VideoSource.FromFile(path)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Probe_of_a_missing_file_says_so()
        => Assert.Throws<FileNotFoundException>(() => Probe(VideoSource.FromFile(Clip("nothing.webm"))));

    [Fact]
    public void Probe_leaves_a_stream_open_and_where_it_was()
    {
        using var stream = File.OpenRead(Clip("vp9.webm"));
        stream.Position = 0;

        Assert.NotNull(Probe(VideoSource.FromStream(stream)));

        Assert.True(stream.CanRead);
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void Probe_stops_when_cancelled()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => Probe(File_("vp9.webm"), cancelled.Token));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void The_pictures_come_in_order_red_then_blue(string clip, string codec)
    {
        var clock = new Clock();
        using var decoder = Open(clip, clock);
        Assert.Equal(codec, decoder.Info.Codec);

        using var first = Next(decoder);
        Assert.True(IsRed(first), $"first picture is {Middle(first)}");
        Assert.Equal(TimeSpan.Zero, first.Time);
        Assert.Equal((96, 64, 384), (first.Width, first.Height, first.Stride));

        var last = first.Time;
        for (var time = 0.1; time < 0.95; time += 0.1)
        {
            clock.Now = TimeSpan.FromSeconds(time + 0.01);
            using var frame = Next(decoder);
            Assert.True(frame.Time > last, $"{frame.Time} after {last}");
            Assert.True(frame.Time <= clock.Now);
            Assert.Equal(time < 0.45, IsRed(frame));
            last = frame.Time;
        }
    }

    [Fact]
    public void Seek_gives_the_picture_shown_there_and_none_from_before()
    {
        var clock = new Clock();
        using var decoder = Open("vp9-long.webm", clock);
        using (Next(decoder))
        {
        }

        Thread.Sleep(200); // pictures from the start are queued by now, and would be due once the clock is later

        clock.Now = TimeSpan.FromSeconds(4.55);
        decoder.Seek(TimeSpan.FromSeconds(4.55));

        using var frame = Next(decoder);
        Assert.InRange(frame.Time.TotalSeconds, 4.45, 4.55);
        Assert.True(IsBlue(frame));

        clock.Now = TimeSpan.FromSeconds(1.05);
        decoder.Seek(TimeSpan.FromSeconds(1.05));
        using var back = Next(decoder);
        Assert.InRange(back.Time.TotalSeconds, 0.95, 1.05);
        Assert.True(IsRed(back));
    }

    [Fact]
    public void A_clock_that_jumps_is_followed_without_a_seek()
    {
        var clock = new Clock();
        using var decoder = Open("vp9-long.webm", clock);
        using (var first = Next(decoder))
            Assert.True(IsRed(first));

        clock.Now = TimeSpan.FromSeconds(4.55);
        using (var forward = NextAt(decoder, clock.Now))
            Assert.True(IsBlue(forward));

        clock.Now = TimeSpan.FromSeconds(1.05);
        using var back = NextAt(decoder, clock.Now);
        Assert.True(IsRed(back));
    }

    /// <summary>The first picture that is for the given time, throwing away the others on the way.</summary>
    private static VideoFrame NextAt(VideoDecoder decoder, TimeSpan time)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            var frame = Next(decoder);
            if (Math.Abs((frame.Time - time).TotalSeconds) <= 0.15)
                return frame;

            frame.Dispose();
        }

        throw new TimeoutException($"no picture for {time}");
    }

    [Fact]
    public void Paused_decoding_stops_and_resume_catches_up()
    {
        var clock = new Clock();
        using var decoder = Open("vp9-long.webm", clock);
        using (Next(decoder))
        {
        }

        decoder.Pause();
        Thread.Sleep(200);
        clock.Now = TimeSpan.FromSeconds(4.55);
        Thread.Sleep(300);

        // What was decoded before can still be had, but nothing new is.
        while (decoder.TryGetFrame() is { } old)
        {
            using (old)
                Assert.True(IsRed(old));
        }

        decoder.Resume();
        using var frame = NextAt(decoder, clock.Now);
        Assert.True(IsBlue(frame));
    }

    [Fact]
    public void A_limit_reduces_the_pictures_and_keeps_their_shape()
    {
        var clock = new Clock();
        using var decoder = Open("vp9.webm", clock, new VideoOptions { MaxWidth = 48 });
        using var frame = Next(decoder);

        Assert.Equal((48, 32, 192), (decoder.Info.Width, decoder.Info.Height, frame.Stride));
        Assert.Equal((96, 64), (decoder.Info.SourceWidth, decoder.Info.SourceHeight));
        Assert.Equal(192 * 32, frame.Pixels.Length);
        Assert.True(IsRed(frame));
    }

    [Fact]
    public void Past_the_end_the_last_picture_stays_and_nothing_goes_wrong()
    {
        var clock = new Clock();
        var errors = new List<Exception>();
        using var decoder = Open("vp9-long.webm", clock);
        decoder.Error += (_, e) => errors.Add(e.Exception);

        clock.Now = TimeSpan.FromSeconds(30);
        using var last = NextAt(decoder, TimeSpan.FromSeconds(5.9));
        Assert.True(IsBlue(last));

        Thread.Sleep(300);
        Assert.Null(decoder.TryGetFrame());
        Assert.Empty(errors);
    }

    [Fact]
    public void A_frame_outlives_the_decoder_and_the_decoder_refuses_afterwards()
    {
        var clock = new Clock();
        var decoder = Open("vp9.webm", clock);
        var frame = Next(decoder);

        decoder.Dispose();
        decoder.Dispose();

        Assert.True(IsRed(frame));
        Assert.Throws<ObjectDisposedException>(() => decoder.TryGetFrame());
        Assert.Throws<ObjectDisposedException>(() => decoder.Seek(TimeSpan.Zero));

        frame.Dispose();
        frame.Dispose();
        Assert.Throws<ObjectDisposedException>(() => frame.Pixels.Length);
    }

    [Fact]
    public void Disposing_while_it_decodes_and_seeks_is_clean()
    {
        for (var round = 0; round < 20; round++)
        {
            var clock = new Clock();
            var decoder = Open("vp9-long.webm", clock);
            clock.Now = TimeSpan.FromSeconds(round % 6);
            decoder.Seek(clock.Now);
            Thread.Sleep(round % 4 * 5);
            decoder.Dispose();
        }
    }

    [Theory]
    [InlineData("vp9-hd.webm")]
    [InlineData("av1-hd.mkv")]
    [InlineData("vp9.webm")] // too small for most hardware: the processor does it, with the same result
    public void Asking_for_the_hardware_gives_the_same_pictures(string clip)
    {
        var clock = new Clock();
        using var decoder = Open(clip, clock, new VideoOptions { HardwareDecoding = true, MaxWidth = 320, MaxHeight = 180 });

        // Whether the hardware did it depends on the machine.
        // Set on a machine known to have it (Windows with a GPU that decodes VP9 and AV1, an Apple Silicon Mac) to hold it to that.
        if (Environment.GetEnvironmentVariable("HIBIKI_EXPECT_HARDWARE") == "1" && clip.Contains("-hd.", StringComparison.Ordinal))
            Assert.True(decoder.Info.UsesHardware);

        using var frame = Next(decoder);
        Assert.True(IsRed(frame));

        clock.Now = TimeSpan.FromSeconds(0.25);
        decoder.Seek(clock.Now);
        using var later = NextAt(decoder, TimeSpan.FromSeconds(0.2));
        Assert.True(IsRed(later) || clip == "vp9.webm");
    }

    [Fact]
    public void The_hardware_is_never_used_without_asking_or_for_a_probe_or_a_stream_that_cannot_seek()
    {
        var clock = new Clock();
        using (var decoder = Open("vp9-hd.webm", clock))
            Assert.False(decoder.Info.UsesHardware);

        Assert.False(Probe(File_("vp9-hd.webm"))!.UsesHardware);

        using var stream = new OneWay(File.ReadAllBytes(Clip("vp9-hd.webm")));
        using var oneWay = VideoDecoder.Open(VideoSource.FromStream(stream), () => clock.Now,
            new VideoOptions { HardwareDecoding = true }, Cancel);
        Assert.False(oneWay.Info.UsesHardware);
    }

    [Theory]
    [InlineData("h264-bframes.mp4", "h264")]
    [InlineData("hevc.mp4", "hevc")]
    public void The_systems_decoders_show_what_this_build_cannot_when_asked(string clip, string codec)
    {
        var asked = new VideoOptions { SystemCodecs = true };
        Assert.Null(Probe(File_(clip)));
        if (VideoSupport.DecoderFor(codec) != VideoDecoderKind.System)
        {
            Assert.Null(VideoProbe.Probe(File_(clip), asked, Cancel));
            Assert.Skip($"This system has no {codec} decoder.");
        }

        using var stream = File.OpenRead(Clip(clip));
        var info = VideoProbe.Probe(VideoSource.FromStream(stream, leaveOpen: true), asked, Cancel);
        Assert.Equal((codec, 320, 180), (info!.Codec, info.Width, info.Height));

        var clock = new Clock();
        using var decoder = Open(clip, clock, asked);
        using (var frame = Next(decoder))
            Assert.True(IsRed(frame));

        clock.Now = TimeSpan.FromSeconds(0.7);
        decoder.Seek(clock.Now);
        using var later = Next(decoder);
        Assert.Equal(TimeSpan.FromSeconds(0.7), later.Time);
        Assert.True(IsBlue(later));
    }

    [Theory]
    [InlineData("h264-hd.mp4", "h264")]
    [InlineData("hevc-hd.mp4", "hevc")]
    public void The_systems_decoders_give_the_same_pictures_with_the_hardware(string clip, string codec)
    {
        Assert.SkipWhen(VideoSupport.DecoderFor(codec) != VideoDecoderKind.System, $"This system has no {codec} decoder.");

        var clock = new Clock();
        using var decoder = Open(clip, clock, new VideoOptions { SystemCodecs = true, HardwareDecoding = true });

        // Only Windows says; which machines have it, as for the hardware test above.
        if (Environment.GetEnvironmentVariable("HIBIKI_EXPECT_HARDWARE") == "1" && OperatingSystem.IsWindows())
            Assert.True(decoder.Info.UsesHardware);

        using var frame = Next(decoder);
        Assert.True(IsRed(frame));

        clock.Now = TimeSpan.FromSeconds(0.25);
        decoder.Seek(clock.Now);
        using var later = NextAt(decoder, TimeSpan.FromSeconds(0.2));
        Assert.True(IsRed(later));
    }

    [Fact]
    public void Ten_bit_H264_is_refused_and_not_given_to_the_systems_decoder()
    {
        // Linux's system decoder is an FFmpeg, which has no such limit.
        Assert.SkipWhen(OperatingSystem.IsLinux(), "FFmpeg decodes 10-bit H.264.");
        Assert.Null(VideoProbe.Probe(File_("h264-10bit.mp4"), new VideoOptions { SystemCodecs = true }, Cancel));
    }

    [Fact]
    public void Each_codec_has_the_decoder_it_should()
    {
        Assert.Equal(VideoDecoderKind.Bundled, VideoSupport.DecoderFor("vp9"));
        Assert.Equal(VideoDecoderKind.None, VideoSupport.DecoderFor("no-such-codec"));
        Assert.NotEqual(VideoDecoderKind.Bundled, VideoSupport.DecoderFor("h264"));
    }

    [Fact]
    public void A_source_without_video_cannot_be_opened()
    {
        var clock = new Clock();
        Assert.Throws<NotSupportedException>(() => Open("h264.mp4", clock));
        Assert.Throws<FileNotFoundException>(() => Open("nothing.webm", clock));
    }

    [Fact]
    public void A_stream_decodes_and_is_left_open_when_asked()
    {
        var clock = new Clock();
        using var stream = File.OpenRead(Clip("vp9.webm"));
        using (var decoder = VideoDecoder.Open(VideoSource.FromStream(stream, leaveOpen: true), () => clock.Now, cancellationToken: Cancel))
        {
            using var frame = Next(decoder);
            Assert.True(IsRed(frame));

            clock.Now = TimeSpan.FromSeconds(0.75);
            decoder.Seek(clock.Now);
            using var later = NextAt(decoder, clock.Now);
            Assert.True(IsBlue(later));
        }

        Assert.True(stream.CanRead);
    }

    [Fact]
    public void A_stream_that_cannot_seek_plays_through_and_says_it_cannot_seek()
    {
        var clock = new Clock();
        using var stream = new OneWay(File.ReadAllBytes(Clip("vp9.webm")));
        using var decoder = VideoDecoder.Open(VideoSource.FromStream(stream), () => clock.Now, cancellationToken: Cancel);

        Assert.False(decoder.Info.CanSeek);
        using (var first = Next(decoder))
            Assert.True(IsRed(first));

        clock.Now = TimeSpan.FromSeconds(0.75);
        using var later = NextAt(decoder, clock.Now);
        Assert.True(IsBlue(later));
        Assert.Throws<NotSupportedException>(() => decoder.Seek(TimeSpan.Zero));
    }

    [Fact]
    public void A_stream_that_throws_is_an_io_error_with_what_it_threw_inside()
    {
        using var stream = new FailingStream();

        var error = Assert.Throws<IOException>(() => VideoDecoder.Open(VideoSource.FromStream(stream), () => TimeSpan.Zero, cancellationToken: Cancel));
        Assert.IsType<TimeoutException>(error.InnerException);
        Assert.Throws<IOException>(() => Probe(VideoSource.FromStream(stream)));
        Assert.True(stream.CanRead); // the stream is the caller's
    }

    /// <summary>Bytes that can only be read forward.</summary>
    private sealed class OneWay(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 1000));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush()
        {
        }
    }

    /// <summary>A stream whose every read throws.</summary>
    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new TimeoutException("the network is gone");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush()
        {
        }
    }
}
