using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Hibiki.Audio;
using Hibiki.Audio.Analysis;
using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg;
using Hibiki.Audio.Miniaudio;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Processors;
using Hibiki.Audio.Stretch;

// Goes through what could work with a JIT and break without one: the native callbacks both ways, managed streams,
// the pipeline and the events. The exit code is the number of checks that failed.
var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
var flac = Path.Combine(fixtures, "tone.flac");
var failures = 0;
var expectJit = args.Contains("--jit", StringComparer.Ordinal);
Check(RuntimeFeature.IsDynamicCodeSupported == expectJit,
    expectJit ? "running with the JIT" : "compiled ahead of time (publish with -p:PublishAot=true)");

var engine = new AudioEngineBuilder().UseOutput(MiniaudioOutputBackend.CreateNull()).UseFFmpeg().UseStretch().Build();
var errors = new ConcurrentQueue<Exception>();
engine.Error += (_, e) => errors.Enqueue(e.Exception);
var ended = new SemaphoreSlim(0);
engine.Ended += (_, _) => ended.Release();

var tapped = new AudioTapBuffer(engine.Format, 4096, 64);
var callbacks = 0;
engine.Pipeline.Register(AudioPipelineStage.PreProcessing, new GainProcessor(0.5f));
engine.Pipeline.Register(AudioPipelineStage.Character, (Span<float> _, in AudioProcessingContext _) => callbacks++);
engine.Pipeline.RegisterTap(AudioPipelineStage.PostProcessing, tapped.Write);

// Every format from its file, then from a stream that can seek.
var files = Directory.GetFiles(fixtures);
Check(files.Length > 0, "fixtures were published");
foreach (var path in files)
{
    foreach (var source in new[] { AudioSource.FromFile(path), AudioSource.FromStream(File.OpenRead(path)) })
    {
        await engine.OpenAsync(source);
        await engine.SeekAsync(TimeSpan.FromSeconds(2.8));
        await PlayToTheEnd($"{Path.GetFileName(path)} from a {source.Kind}");
    }
}

Check(callbacks > 0, "the callback ran");
Check(tapped.TryRead(new float[tapped.MaximumSamples], out var count, out _) && count > 0, "the tap delivered");

await engine.OpenAsync(AudioSource.FromStream(new OneWay(File.ReadAllBytes(flac))));
Check(!engine.CanSeek, "a one-way stream cannot seek");
await PlayToTheEnd("a one-way stream");

try
{
    await engine.OpenAsync(AudioSource.FromStream(new Broken()));
    Check(false, "a throwing stream fails to open");
}
catch (IOException exception)
{
    Check(exception.InnerException is TimeoutException, "what the stream threw comes with the failure");
}

using (var cancellation = new CancellationTokenSource())
{
    try
    {
        var source = AudioSource.FromStream(new Cancelling(File.ReadAllBytes(flac), cancellation));
        await engine.OpenAsync(source, cancellation.Token);
        Check(false, "a running open is cancelled");
    }
    catch (OperationCanceledException)
    {
        Check(engine.State == AudioEngineState.Closed, "a cancelled open leaves the engine closed");
    }
}

await engine.OpenAsync(AudioSource.FromFile(flac));
await engine.PlayAsync();
await engine.SetDeviceAsync(engine.GetDevices()[0].Id);
await engine.SetDeviceAsync(null);
Check(engine.CurrentDevice is { IsDefault: true, Name.Length: > 0 }, "the device was switched and back");
Check(await ended.WaitAsync(TimeSpan.FromSeconds(10)), "playback ends after switching devices");

engine.Speed = 1.5;
engine.KeepPitch = true;
engine.PitchShift = 3;
await engine.OpenAsync(AudioSource.FromFile(flac));
await PlayToTheEnd("a time-stretched file");

var bypassed = engine.GetDiagnostics().BypassedProcessors;
await engine.DisposeAsync(); // events come in order, so any error was in before the last Ended waited for
Check(bypassed == 0 && errors.IsEmpty, $"no errors: {bypassed} bypassed, {string.Join("; ", errors.Select(e => e.Message))}");

Console.WriteLine(failures == 0 ? $"all passed, {files.Length} formats" : $"{failures} failed");
return failures;

async Task PlayToTheEnd(string what)
{
    await engine.PlayAsync();
    Check(await ended.WaitAsync(TimeSpan.FromSeconds(10)), $"{what} plays to the end");
}

void Check(bool passed, string what)
{
    if (!passed)
    {
        failures++;
        Console.WriteLine("failed: " + what);
    }
}

internal sealed class OneWay(byte[] bytes) : MemoryStream(bytes)
{
    public override bool CanSeek => false;

    public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
}

internal sealed class Broken() : MemoryStream(new byte[100])
{
    public override int Read(Span<byte> buffer) => throw new TimeoutException("gone");
}

/// <summary>Cancels at the first read, which is while it is being opened.</summary>
internal sealed class Cancelling(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
{
    public override int Read(Span<byte> buffer)
    {
        cancellation.Cancel();
        return base.Read(buffer);
    }
}
