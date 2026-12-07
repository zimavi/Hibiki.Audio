using System.Buffers.Binary;
using System.Text;
using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg;

namespace Hibiki.Audio.IntegrationTests;

/// <summary>Each format on a small file: what it says of itself, what it decodes to, and where seeking lands.</summary>
public sealed class FormatTests : IDisposable
{
    private const int SourceFrames = 132300; // 3 s at 44.1 kHz, as Fixtures/make-fixtures.py makes them
    private readonly string _folder = Directory.CreateTempSubdirectory("hibiki-formats-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static IAudioDecoder Open(string path, int rate) =>
        FFmpegDecoderBackend.Create().Open(AudioSource.FromFile(path), new AudioFormat(rate, 2));

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static float[] ReadAll(IAudioDecoder decoder)
    {
        var all = new List<float>();
        var buffer = new float[2018];
        for (int frames; (frames = decoder.Read(buffer)) > 0;)
            all.AddRange(buffer.AsSpan(0, frames * 2));

        return [.. all];
    }

    private static double Source(int frame, int channel, int rate)
    {
        var t = (double)frame / rate;
        return channel == 0
            ? 0.5 * Math.Sin(2 * Math.PI * (200 * t + 3800 / 6.0 * t * t))
            : 0.25 * Math.Sin(2 * Math.PI * 1000 * t);
    }

    private static float LargestDifference(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        var largest = 0f;
        for (var i = 0; i < Math.Min(expected.Length, actual.Length); i++)
            largest = Math.Max(largest, Math.Abs(expected[i] - actual[i]));

        return largest;
    }

    // offset: where the source's first frame is in the output. Only WMA (FFmpeg loses its first block), raw AAC (which
    // cannot say how much the encoder added in front) and Musepack (whose decoder runs 481 late) are not at 0.
    // seekError: AAC fills some bands with noise that is not the same twice.
    [Theory]
    [InlineData("tone.aiff", "pcm_s16be", 16, 132300, 132300, 0, 0.0001)]
    [InlineData("tone.flac", "flac", 16, 132300, 132300, 0, 0.0001)]
    [InlineData("tone-alac.m4a", "alac", 16, 132300, 132300, 0, 0.0001)]
    [InlineData("tone.wv", "wavpack", 16, 132300, 132300, 0, 0.0001)]
    [InlineData("tone.tta", "tta", 16, 132300, 132300, 0, 0.0001)]
    [InlineData("tone.mp3", "mp3", null, 132300, 132300, 0, 0.0001)]
    [InlineData("tone.m4a", "aac", null, 132300, 132300, 0, 0.02)]
    [InlineData("tone.aac", "aac", null, 134144, 134144, 1024, 0.02)]
    [InlineData("tone.ogg", "vorbis", null, 132300, 132300, 0, 0.0001)]
    [InlineData("tone.opus", "opus", null, 144000, 144000, 0, 0.0001)]
    [InlineData("tone.wma", "wmav2", null, 132300, 131072, -2048, 0.0001)]
    [InlineData("tone.mpc", "musepack8", null, 133632, 133632, 481, 0.0001)]
    public void A_format_is_described_decoded_to_its_end_and_sought(
        string file, string codec, int? bits, int length, int decoded, int offset, double seekError)
    {
        var rate = codec == "opus" ? 48000 : 44100;
        using var decoder = Open(Fixture(file), rate);

        Assert.Equal((codec, rate, 2, bits), (decoder.Info.Codec, decoder.Info.SampleRate, decoder.Info.Channels, decoder.Info.BitsPerSample));
        Assert.Equal((length, true), ((int)decoder.Length!.Value, decoder.CanSeek));

        var all = ReadAll(decoder);
        Assert.Equal(decoded, all.Length / 2);

        // Away from the ends, where lossy codecs ring. One frame out of place would give an error several times this.
        double error = 0;
        const int from = 4000, count = 100000;
        for (var frame = from; frame < from + count; frame++)
        {
            for (var channel = 0; channel < 2; channel++)
                error += Math.Pow(all[(frame + offset) * 2 + channel] - Source(frame, channel, rate), 2);
        }

        Assert.InRange(Math.Sqrt(error / count / 2), 0, bits is null ? 0.02 : 0.0001);

        foreach (var target in new[] { 120000, 0, 90001, 1000, 44101, 50000, 30000, decoded - 100 })
        {
            decoder.Seek(target);
            var rest = ReadAll(decoder);
            Assert.True(rest.Length / 2 == decoded - target, $"seeking to {target} left {rest.Length / 2} frames");
            var difference = LargestDifference(all.AsSpan(target * 2), rest);
            Assert.True(difference <= seekError, $"seeking to {target} differs by {difference}");
        }

        using var unread = Open(Fixture(file), rate);
        unread.Seek(90001);
        Assert.InRange(LargestDifference(all.AsSpan(90001 * 2), ReadAll(unread)), 0, (float)seekError);
    }

    [Fact]
    public void A_length_an_MP3_does_not_say_is_found_by_reading_it_through()
    {
        using var decoder = Open(Fixture("tone-vbr.mp3"), 44100);
        var length = decoder.Length;
        var all = ReadAll(decoder);

        Assert.Equal(all.Length / 2, length);
        Assert.InRange(all.Length / 2, SourceFrames, SourceFrames + 4000); // with what the encoder adds

        decoder.Seek(100001);
        var rest = ReadAll(decoder);
        Assert.Equal(all.Length / 2 - 100001, rest.Length / 2);
        Assert.InRange(LargestDifference(all.AsSpan(100001 * 2), rest), 0, 0.0001f);
    }

    [Fact]
    public void Seeking_a_resampled_file_lands_in_the_same_place()
    {
        using var decoder = Open(Fixture("tone.wma"), 48000);
        var all = ReadAll(decoder);

        decoder.Seek(100000);
        var rest = ReadAll(decoder);

        Assert.InRange(rest.Length / 2, all.Length / 2 - 100000 - 2, all.Length / 2 - 100000 + 2);
        Assert.InRange(LargestDifference(all.AsSpan(200000), rest), 0, 0.05f);
    }

    // ---- DSD: made here, as it is too large to keep in the repository ----

    private const int DsdRate = 2822400;
    private const int DsdBytes = 172 * 4096; // per channel: whole DSF blocks, just under 2 s

    /// <summary>One bit per sample of a sine at half scale, by first-order sigma-delta, eight to a byte.</summary>
    private static byte[] Dsd(double frequency, bool lowBitFirst)
    {
        var bytes = new byte[DsdBytes];
        double sum = 0, last = 0;
        for (var i = 0; i < DsdBytes * 8; i++)
        {
            sum += 0.5 * Math.Sin(2 * Math.PI * frequency * i / DsdRate) - last;
            last = sum >= 0 ? 1 : -1;
            if (last > 0)
                bytes[i / 8] |= (byte)(1 << (lowBitFirst ? i % 8 : 7 - i % 8));
        }

        return bytes;
    }

    private static byte[] Bytes(string id) => Encoding.ASCII.GetBytes(id);

    private static byte[] Little(long value, int size)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes[..size];
    }

    private static byte[] Big(long value, int size)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes[(8 - size)..];
    }

    private string Dsf()
    {
        byte[] left = Dsd(1000, lowBitFirst: true), right = Dsd(500, lowBitFirst: true);
        var data = Enumerable.Range(0, DsdBytes / 4096).SelectMany(block =>
            left.Skip(block * 4096).Take(4096).Concat(right.Skip(block * 4096).Take(4096))).ToArray();

        var path = Path.Combine(_folder, "tone.dsf");
        File.WriteAllBytes(path,
        [
            .. Bytes("DSD "), .. Little(28, 8), .. Little(28 + 52 + 12 + data.Length, 8), .. Little(0, 8),
            .. Bytes("fmt "), .. Little(52, 8), .. Little(1, 4), .. Little(0, 4), .. Little(2, 4), .. Little(2, 4),
            .. Little(DsdRate, 4), .. Little(1, 4), .. Little(DsdBytes * 8L, 8), .. Little(4096, 4), .. Little(0, 4),
            .. Bytes("data"), .. Little(12 + data.Length, 8), .. data,
        ]);
        return path;
    }

    private string Dff()
    {
        byte[] left = Dsd(1000, lowBitFirst: false), right = Dsd(500, lowBitFirst: false);
        var data = Enumerable.Range(0, DsdBytes).SelectMany(i => new[] { left[i], right[i] }).ToArray();

        static byte[] Chunk(string id, params byte[] content) =>
            [.. Bytes(id), .. Big(content.Length, 8), .. content, .. new byte[content.Length % 2]];

        var path = Path.Combine(_folder, "tone.dff");
        File.WriteAllBytes(path, Chunk("FRM8",
        [
            .. Bytes("DSD "),
            .. Chunk("FVER", 1, 5, 0, 0),
            .. Chunk("PROP",
            [
                .. Bytes("SND "),
                .. Chunk("FS  ", Big(DsdRate, 4)),
                .. Chunk("CHNL", [.. Big(2, 2), .. Bytes("SLFTSRGT")]),
                .. Chunk("CMPR", [.. Bytes("DSD "), 14, .. Bytes("not compressed")]),
            ]),
            .. Chunk("DSD ", data),
        ]));
        return path;
    }

    /// <summary>The amplitude at one frequency in one channel, wherever its phase is.</summary>
    private static double Amplitude(float[] samples, int channel, double frequency)
    {
        double real = 0, imaginary = 0;
        const int from = 4410, count = 44100;
        for (var frame = from; frame < from + count; frame++)
        {
            var angle = 2 * Math.PI * frequency * frame / 44100;
            real += samples[frame * 2 + channel] * Math.Cos(angle);
            imaginary += samples[frame * 2 + channel] * Math.Sin(angle);
        }

        return 2 * Math.Sqrt(real * real + imaginary * imaginary) / count;
    }

    [Theory]
    [InlineData("dsd_lsbf_planar")]
    [InlineData("dsd_msbf")]
    public void DSD_says_its_one_bit_rate_and_plays_as_sound(string codec)
    {
        using var decoder = Open(codec == "dsd_msbf" ? Dff() : Dsf(), 44100);

        Assert.Equal((codec, DsdRate, 2, 1), (decoder.Info.Codec, decoder.Info.SampleRate, decoder.Info.Channels, decoder.Info.BitsPerSample));
        Assert.Equal(DsdBytes / 8, decoder.Length);

        var all = ReadAll(decoder);
        Assert.Equal(DsdBytes / 8, all.Length / 2);
        Assert.Equal(0.5, Amplitude(all, 0, 1000), 0.02);
        Assert.Equal(0.5, Amplitude(all, 1, 500), 0.02);
        Assert.InRange(Amplitude(all, 0, 500), 0, 0.01);

        decoder.Seek(70000);
        var rest = ReadAll(decoder);
        Assert.Equal(all.Length / 2 - 70000, rest.Length / 2);
        Assert.InRange(LargestDifference(all.AsSpan(140000), rest), 0, 0.01f);
    }
}
