using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg;
using Hibiki.Audio.Miniaudio;

namespace Hibiki.Audio.IntegrationTests;

/// <summary>Files that are not whole: what can be played is, and what cannot says so.</summary>
public sealed class DamagedFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hibiki-damaged-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A copy of a fixture, cut to part of it, or with the bytes between two points of it turned to noise.</summary>
    private string Damaged(string fixture, double from = 0, double to = 0, double keep = 1)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        new Random(1).NextBytes(bytes.AsSpan((int)(bytes.Length * from), (int)(bytes.Length * (to - from))));

        var path = Path.Combine(_folder, fixture);
        File.WriteAllBytes(path, bytes[..(int)(bytes.Length * keep)]);
        return path;
    }

    private static int Play(string path)
    {
        using var decoder = FFmpegDecoderBackend.Create().Open(AudioSource.FromFile(path), new AudioFormat(44100, 2));
        var buffer = new float[2048];
        var total = 0;
        for (int frames; (frames = decoder.Read(buffer)) > 0;)
            total += frames;

        return total;
    }

    // The files are 132300 frames long; half the bytes of one is about half of it.
    [Theory]
    [InlineData("tone.flac")]
    [InlineData("tone.mp3")]
    [InlineData("tone.wv")]
    [InlineData("tone.ogg")]
    public void A_cut_off_file_plays_to_where_it_is_cut(string fixture) =>
        Assert.InRange(Play(Damaged(fixture, keep: 0.6)), 40000, 100000);

    [Theory]
    [InlineData("tone.flac")]
    [InlineData("tone.mp3")]
    [InlineData("tone.wv")] // a block header is among what is lost
    [InlineData("tone.m4a")]
    public void Damage_in_the_middle_is_passed_over(string fixture) =>
        Assert.InRange(Play(Damaged(fixture, from: 0.4, to: 0.45)), 85000, 134000);

    [Fact]
    public async Task A_file_that_is_mostly_damage_faults_the_engine_where_the_damage_begins()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var path = Damaged("tone.m4a", from: 0.25, to: 0.9); // the index, at the end, is spared
        Assert.Throws<IOException>(() => Play(path));

        await using var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).UseFFmpeg().Build();
        var failed = new TaskCompletionSource<Exception>();
        engine.Error += (_, e) => failed.TrySetResult(e.Exception);
        await engine.OpenAsync(AudioSource.FromFile(path), cancellation);
        await engine.PlayAsync(cancellation);

        Assert.IsType<IOException>(await failed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation));
        Assert.Equal(AudioEngineState.Faulted, engine.State);
    }
}
