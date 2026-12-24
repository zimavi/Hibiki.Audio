using System.Diagnostics;
using Hibiki.Audio.Video;

namespace Hibiki.Audio.IntegrationTests;

/// <summary>
/// H.264 and HEVC through an FFmpeg of the user's. scripts/build-video-external.sh builds one for each version, with the
/// decoders, in Hibiki.Audio.Native/build/video-external-linux-x64/&lt;avcodec major&gt;; this reads the folder named by
/// HIBIKI_EXTERNAL_FFMPEG (the one test run loads only one FFmpeg, so one folder). Linux and Windows so far.
/// </summary>
public sealed class ExternalFFmpegTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string Clip(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "video", name);

    private static string Folder()
    {
        var folder = Environment.GetEnvironmentVariable("HIBIKI_EXTERNAL_FFMPEG");
        Assert.SkipUnless((OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) && Directory.Exists(folder),
            "Set HIBIKI_EXTERNAL_FFMPEG to a folder scripts/build-video-external.sh made, on Linux or Windows.");
        return Path.GetFullPath(folder!);
    }

    private static VideoOptions Options() => new() { FFmpegFolder = Folder() };

    private sealed class Clock
    {
        private long _ticks;

        public TimeSpan Now
        {
            get => TimeSpan.FromTicks(Volatile.Read(ref _ticks));
            set => Volatile.Write(ref _ticks, value.Ticks);
        }
    }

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

    private static bool Red(VideoFrame frame)
    {
        var at = (frame.Height / 2) * frame.Stride + (frame.Width / 2) * 4;
        return frame.Pixels[at + 2] > 180 && frame.Pixels[at] < 80;
    }

    [Fact]
    public void The_folders_ffmpeg_is_loaded_and_says_which_version()
    {
        var status = VideoSupport.LoadExternalFFmpeg(Folder());
        Assert.Equal(ExternalFFmpegState.Loaded, status.State);
        Assert.Matches(@"^\d", status.Version);
    }

    [Fact]
    public void Another_folder_needs_a_restart_once_one_is_loaded()
    {
        VideoSupport.LoadExternalFFmpeg(Folder());
        Assert.Equal(ExternalFFmpegState.RestartNeeded, VideoSupport.LoadExternalFFmpeg(Path.GetFullPath("nowhere")).State);
        Assert.Equal(ExternalFFmpegState.RestartNeeded, VideoSupport.LoadExternalFFmpeg(null).State);
    }

    [Fact]
    public void Each_codec_has_the_decoder_it_should()
    {
        var options = Options();
        Assert.Equal(VideoDecoderKind.External, VideoSupport.DecoderFor("h264", options));
        Assert.Equal(VideoDecoderKind.External, VideoSupport.DecoderFor("hevc", options));
        Assert.Equal(VideoDecoderKind.Bundled, VideoSupport.DecoderFor("vp9", options));
        Assert.Equal(VideoDecoderKind.None, VideoSupport.DecoderFor("no-such-codec", options));
        if (OperatingSystem.IsLinux()) // Windows has its own decoder to report
            Assert.Equal(VideoDecoderKind.None, VideoSupport.DecoderFor("h264", new VideoOptions()));
    }

    [Theory]
    [InlineData("h264-bframes.mp4", "h264", true)]
    [InlineData("hevc.mp4", "hevc", true)]
    [InlineData("h264-10bit.mp4", "h264", false)] // what the operating systems' decoders refuse; this clip is all red
    public void H264_and_HEVC_are_shown_from_a_file(string clip, string codec, bool blueAfterHalf)
    {
        var options = Options();
        var info = VideoProbe.Probe(VideoSource.FromFile(Clip(clip)), options, Cancel);
        Assert.Equal((codec, 320, 180), (info!.Codec, info.Width, info.Height));
        Assert.Null(VideoProbe.Probe(VideoSource.FromFile(Clip(clip)), new VideoOptions(), Cancel));

        var clock = new Clock();
        using var decoder = VideoDecoder.Open(VideoSource.FromFile(Clip(clip)), () => clock.Now, options, Cancel);
        using (var frame = Next(decoder))
            Assert.True(Red(frame));

        clock.Now = TimeSpan.FromSeconds(0.7);
        decoder.Seek(clock.Now);
        using var later = Next(decoder);
        Assert.Equal(TimeSpan.FromSeconds(0.7), later.Time);
        Assert.Equal(!blueAfterHalf, Red(later));
    }

    [Theory]
    [InlineData("h264-hd.mp4")]
    [InlineData("hevc-hd.mp4")]
    public void Asking_for_the_hardware_gives_the_same_pictures(string clip)
    {
        var options = new VideoOptions { FFmpegFolder = Folder(), HardwareDecoding = true };
        var clock = new Clock();
        using var decoder = VideoDecoder.Open(VideoSource.FromFile(Clip(clip)), () => clock.Now, options, Cancel);

        // The stand-in FFmpeg has no hardware decoding. Set on a machine and FFmpeg known to have it to hold them to it.
        if (Environment.GetEnvironmentVariable("HIBIKI_EXPECT_HARDWARE") == "1")
            Assert.True(decoder.Info.UsesHardware);

        using var frame = Next(decoder);
        Assert.True(Red(frame));

        clock.Now = TimeSpan.FromSeconds(0.25);
        decoder.Seek(clock.Now);
        using var later = Next(decoder);
        Assert.True(Red(later));
    }

    [Fact]
    public void A_stream_is_taken_back_to_its_start_for_the_second_try()
    {
        // Hibiki's own FFmpeg reads the beginning and finds nothing it can show; the user's then reads it all.
        using var stream = File.OpenRead(Clip("h264-bframes.mp4"));
        var info = VideoProbe.Probe(VideoSource.FromStream(stream, leaveOpen: true), Options(), Cancel);
        Assert.Equal("h264", info!.Codec);
        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void What_Hibikis_own_FFmpeg_decodes_stays_with_it()
    {
        var info = VideoProbe.Probe(VideoSource.FromFile(Clip("vp9.webm")), Options(), Cancel);
        Assert.Equal("vp9", info!.Codec);
    }

    [Fact]
    public void A_video_neither_decodes_is_none()
    {
        Assert.Null(VideoProbe.Probe(VideoSource.FromFile(Clip("cover-art.m4a")), Options(), Cancel));
        Assert.Throws<NotSupportedException>(() =>
            VideoDecoder.Open(VideoSource.FromFile(Clip("cover-art.m4a")), () => TimeSpan.Zero, Options(), Cancel));
    }
}
