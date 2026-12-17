using System.Text;
using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg;
using Hibiki.Audio.Miniaudio;
using Hibiki.Audio.Pipeline;

namespace Hibiki.Audio.IntegrationTests;

/// <summary>The FFmpeg backend with its native libraries, on WAV files written here.</summary>
public sealed class FFmpegDecoderTests : IDisposable
{
    private static readonly AudioFormat Stereo = new(48000, 2);
    private readonly string _folder = Directory.CreateTempSubdirectory("hibiki-ffmpeg-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static short Ramp(int frame, int channel) => (short)((frame * 7L + channel * 1000) % 60000 - 30000);

    private string Wav(string name, int channels, int rate, int frames, Func<int, int, short> sample)
    {
        var path = Path.Combine(_folder, name);
        using var writer = new BinaryWriter(File.Create(path));
        var data = frames * channels * 2;
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + data);
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * channels * 2);
        writer.Write((short)(channels * 2));
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(data);
        for (var frame = 0; frame < frames; frame++)
        {
            for (var channel = 0; channel < channels; channel++)
                writer.Write(sample(frame, channel));
        }

        return path;
    }

    private static List<float> ReadAll(IAudioDecoder decoder)
    {
        var all = new List<float>();
        var buffer = new float[2018];
        for (int frames; (frames = decoder.Read(buffer)) > 0;)
            all.AddRange(buffer.AsSpan(0, frames * 2));

        return all;
    }

    [Fact]
    public void A_file_is_described_decoded_exactly_and_can_be_sought()
    {
        const int length = 96000;
        var path = Wav("ü 音.wav", 2, 48000, length, Ramp);
        var decoder = FFmpegDecoderBackend.Create().Open(AudioSource.FromFile(path), Stereo, TestContext.Current.CancellationToken);

        Assert.Equal(new AudioSourceInfo("pcm_s16le", 48000, 2, 16, 1536000), decoder.Info);
        Assert.Equal((length, true), (decoder.Length, decoder.CanSeek));

        var expected = Enumerable.Range(0, length * 2).Select(i => Ramp(i / 2, i % 2) / 32768f).ToList();
        Assert.Equal(expected, ReadAll(decoder));

        decoder.Seek(50000);
        Assert.Equal(expected[100000..], ReadAll(decoder));
        decoder.Seek(length);
        Assert.Empty(ReadAll(decoder));
        Assert.Throws<ArgumentOutOfRangeException>(() => decoder.Seek(-1));

        decoder.Dispose();
        decoder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => decoder.Read(new float[4]));
    }

    [Fact]
    public void The_backend_says_what_it_decodes()
    {
        var backend = FFmpegDecoderBackend.Create();
        Assert.True(backend.CanDecode("aac"));
        Assert.True(backend.CanDecode("pcm_s16le"));
        Assert.False(backend.CanDecode("eac3"));
        Assert.False(backend.CanDecode("no-such-codec"));
    }

    [Fact]
    public void What_cannot_be_opened_says_why()
    {
        var backend = FFmpegDecoderBackend.Create();
        var missing = Path.Combine(_folder, "nothing.wav");
        var garbage = Path.Combine(_folder, "garbage.wav");
        File.WriteAllBytes(garbage, [.. Enumerable.Range(0, 4000).Select(i => (byte)(i * 31 % 97))]);

        Assert.Equal(missing, Assert.Throws<FileNotFoundException>(() => backend.Open(AudioSource.FromFile(missing), Stereo, TestContext.Current.CancellationToken)).FileName);
        Assert.Contains("garbage.wav", Assert.Throws<IOException>(() => backend.Open(AudioSource.FromFile(garbage), Stereo, TestContext.Current.CancellationToken)).Message);
        Assert.Throws<IOException>(() => backend.Open(AudioSource.FromStream(new MemoryStream()), Stereo, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_engine_goes_on_from_one_file_to_the_next_with_nothing_in_between()
    {
        var cancellation = TestContext.Current.CancellationToken;

        // A different level in each, so that the join shows, and silence between them would too.
        var first = Wav("first.wav", 2, 48000, 24000, (_, _) => 8192);
        var second = Wav("second.wav", 2, 48000, 12000, (_, _) => 16384);
        await using var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).UseFFmpeg().Build();
        var errors = new List<Exception>();
        var ended = new SemaphoreSlim(0);
        var advanced = 0;
        var tapped = new List<float>();
        engine.Error += (_, e) => errors.Add(e.Exception);
        engine.Ended += (_, _) => ended.Release();
        engine.Advanced += (_, _) => advanced++;
        engine.Pipeline.RegisterTap(AudioPipelineStage.Input, (ReadOnlySpan<float> samples, in AudioProcessingContext _) =>
            tapped.AddRange(samples));

        await engine.OpenAsync(AudioSource.FromFile(first), cancellation);
        await engine.SetNextAsync(AudioSource.FromFile(second), cancellation);
        await engine.PlayAsync(cancellation);
        Assert.True(await ended.WaitAsync(TimeSpan.FromSeconds(10), cancellation), "the end");

        Assert.Equal(Enumerable.Repeat(0.25f, 48000).Concat(Enumerable.Repeat(0.5f, 24000)), tapped);
        Assert.Equal(1, advanced);
        Assert.Equal(TimeSpan.FromSeconds(0.25), engine.Duration);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task The_engine_plays_a_file_to_its_end_and_again_from_where_it_is_sought()
    {
        var cancellation = TestContext.Current.CancellationToken;

        // Mono at 44.1 kHz, so it is both resampled and put on both sides.
        var path = Wav("half.wav", 1, 44100, 22050, (frame, _) => (short)(16384 * Math.Sin(2 * Math.PI * 440 * frame / 44100)));
        await using var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).UseFFmpeg().Build();
        var errors = new List<Exception>();
        var ended = new SemaphoreSlim(0);
        var peaks = new float[2];
        engine.Error += (_, e) => errors.Add(e.Exception);
        engine.Ended += (_, _) => ended.Release();
        engine.Pipeline.RegisterTap(AudioPipelineStage.Input, (ReadOnlySpan<float> samples, in AudioProcessingContext _) =>
        {
            for (var i = 0; i < samples.Length; i++)
                peaks[i % 2] = Math.Max(peaks[i % 2], samples[i]);
        });

        await engine.OpenAsync(AudioSource.FromFile(path), cancellation);
        Assert.Equal(TimeSpan.FromSeconds(0.5), engine.Duration);
        Assert.Equal(44100, engine.SourceInfo!.SampleRate);
        await engine.PlayAsync(cancellation);
        Assert.True(await ended.WaitAsync(TimeSpan.FromSeconds(10), cancellation), "the end");
        Assert.Equal(0.5, engine.Position.TotalSeconds, 0.001);
        Assert.Equal(0.5f, peaks[0], 0.01f);
        Assert.Equal(peaks[0], peaks[1]);

        await engine.SeekAsync(TimeSpan.FromSeconds(0.25), cancellation);
        await engine.PlayAsync(cancellation);
        Assert.True(await ended.WaitAsync(TimeSpan.FromSeconds(10), cancellation), "the end after seeking");
        Assert.Empty(errors);

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => engine.OpenAsync(AudioSource.FromFile(Path.Combine(_folder, "nothing.wav")), cancellation));
        Assert.Equal(AudioEngineState.Closed, engine.State);
    }
}
