using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Hibiki.Audio;
using Hibiki.Audio.Backends;
using Hibiki.Audio.FFmpeg;
using Hibiki.Audio.Miniaudio;
using Hibiki.Audio.Pipeline;
using Hibiki.Audio.Player;
using Hibiki.Audio.Processors;
using Hibiki.Audio.Stretch;

const string Usage = "Usage: Hibiki.Audio.Player [--crossfade <0-30 seconds>] <audio file> [more files, played after it]";
const string Keys = """
    space  play / pause          left, right  back / forward 5 s     up, down  volume     [, ]  speed     k  keep pitch     , .  pitch shift
    1      low-pass on / off     2  echo on / off                    3         left side only on / off         4         EQ on / off         5  reverb on / off
    0      all effects off at once   s  stop   d  next output device h  these keys   q  quit
    """;

var crossfade = TimeSpan.Zero; // zero: the files follow one another without gaps
if (args is ["--crossfade", var seconds, ..]
    && double.TryParse(seconds, CultureInfo.InvariantCulture, out var length) && length is >= 0 and <= 30)
{
    crossfade = TimeSpan.FromSeconds(length);
    args = args[2..];
}

if (args is not [var path, ..] || path.StartsWith('-'))
{
    Console.WriteLine(Usage);
    return args is ["-h" or "--help"] ? 0 : 1;
}

(string Name, AudioPipelineStage Stage, Func<IAudioProcessor> Create)[] effects =
[
    ("low-pass", AudioPipelineStage.Character, () => new LowPass()),
    ("echo", AudioPipelineStage.Spatial, () => new Echo()),
    ("left", AudioPipelineStage.PostProcessing, () => new BalanceProcessor(-1)),
    ("eq", AudioPipelineStage.Character, () => new ParametricEqualizer
    {
        // Some random rock preset
        Bands =
        [
            new EqualizerBand(EqualizerFilterType.Peak, 80, 3, 0.7),
            new EqualizerBand(EqualizerFilterType.Peak, 250, -2.5, 1.4),
            new EqualizerBand(EqualizerFilterType.Peak, 1500, 1.5, 1),
            new EqualizerBand(EqualizerFilterType.Peak, 4000, 3.5, 1.2),
            new EqualizerBand(EqualizerFilterType.Peak, 10000, 2.5, 0.74),
        ],
        AutoPreamp = true
    }),
    ("reverb", AudioPipelineStage.Spatial, () => new ReverbProcessor()),
];
var active = new IAudioRegistration?[effects.Length];
var messages = new ConcurrentQueue<string>(); // events come on another thread; only the loop below writes
var quit = false;
var devicePick = 0; // 0 is the system default, then the devices in the order listed
var width = 0;
var upcoming = new Queue<string>(args.Skip(1));

try
{
    await using var engine = new AudioEngineBuilder().UseMiniaudio().UseFFmpeg().UseStretch().Build();
    var finished = false; // set by the events, so that their messages are in before the loop stops
    engine.Error += (_, e) =>
    {
        messages.Enqueue($"error: {e.Exception.Message}");
        if (engine.State == AudioEngineState.Faulted)
            Volatile.Write(ref finished, true);
    };
    engine.DeviceChanged += (_, _) => messages.Enqueue(Output(engine));
    var interactive = !Console.IsInputRedirected;
    engine.Ended += (_, _) =>
    {
        messages.Enqueue(interactive ? "end of file; space plays it again" : "end of file");
        Volatile.Write(ref finished, true);
    };
    engine.Advanced += async (_, e) =>
    {
        messages.Enqueue($"now: {Path.GetFileName(e.Source.Path)}");
        await QueueNext(engine);
    };
    await engine.OpenAsync(AudioSource.FromFile(path));

    var info = engine.SourceInfo!;
    Console.WriteLine(
        $"{Path.GetFileName(path)}: {info.Codec}, {info.SampleRate} Hz, {info.Channels} ch"
        + (info.BitsPerSample is { } bits ? $", {bits} bit" : "")
        + (info.BitRate is { } rate ? $", {rate / 1000} kbit/s" : ""));

    Console.WriteLine(Output(engine));
    Console.WriteLine(interactive ? Keys : "No keyboard: playing the file once.");
    Console.CancelKeyPress += (_, e) => (e.Cancel, quit) = (true, true);
    await engine.PlayAsync();
    await QueueNext(engine);

    var status = Stopwatch.StartNew();
    while (!quit)
    {
        while (interactive && !quit && Console.KeyAvailable)
        {
            try
            {
                await Handle(engine, Console.ReadKey(intercept: true));
            }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or IOException
                or AudioBackendException)
            {
                messages.Enqueue($"error: {exception.Message}");
            }
        }

        while (messages.TryDequeue(out var message))
            WriteLine(message);

        if (status.ElapsedMilliseconds >= 100)
        {
            WriteStatus(engine);
            status.Restart();
        }

        if (!interactive && Volatile.Read(ref finished))
            break;

        // Short, so that a key is acted on at once; the status line needs no such hurry.
        await Task.Delay(10);
    }

    var faulted = engine.State == AudioEngineState.Faulted;
    await engine.DisposeAsync();
    while (messages.TryDequeue(out var message))
        WriteLine(message);

    Console.WriteLine();
    return faulted ? 1 : 0;
}
catch (Exception exception) when (exception is IOException or AudioBackendException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

async Task Handle(AudioEngine engine, ConsoleKeyInfo key)
{
    var step = TimeSpan.FromSeconds(5);
    switch (key.Key)
    {
        case ConsoleKey.Spacebar:
            await (engine.State == AudioEngineState.Playing ? engine.PauseAsync() : engine.PlayAsync());
            break;
        case ConsoleKey.LeftArrow:
            await engine.SeekAsync(engine.Position > step ? engine.Position - step : TimeSpan.Zero);
            break;
        case ConsoleKey.RightArrow:
            await engine.SeekAsync(engine.Position + step);
            break;
        case ConsoleKey.UpArrow:
            engine.Volume = Math.Min(2, MathF.Round(engine.Volume * 20 + 1) / 20);
            break;
        case ConsoleKey.DownArrow:
            engine.Volume = Math.Max(0, MathF.Round(engine.Volume * 20 - 1) / 20);
            break;
        case var _ when key.KeyChar is '[' or ']':
            engine.Speed = Math.Clamp(Math.Round(engine.Speed * 20 + (key.KeyChar == ']' ? 1 : -1)) / 20, 0.5, 2);
            break;
        case ConsoleKey.K:
            engine.KeepPitch = !engine.KeepPitch;
            break;
        case var _ when key.KeyChar is ',' or '.':
            engine.PitchShift = Math.Clamp(engine.PitchShift + (key.KeyChar == '.' ? 1 : -1), -12, 12);
            break;
        case ConsoleKey.S:
            await engine.StopAsync();
            break;
        case ConsoleKey.Q or ConsoleKey.Escape:
            quit = true;
            break;
        case ConsoleKey.D:
            var devices = engine.GetDevices();
            devicePick = (devicePick + 1) % (devices.Count + 1);
            await engine.SetDeviceAsync(devicePick == 0 ? null : devices[devicePick - 1].Id);
            break;
        case ConsoleKey.H:
            WriteLine(Keys);
            break;
        default:
            if (key.KeyChar is >= '1' and <= '5')
            {
                Toggle(engine, key.KeyChar - '1');
            }
            else if (key.KeyChar == '0')
            {
                engine.Pipeline.Update(() => Array.ForEach(active, registration => registration?.Dispose()));
                Array.Clear(active);
            }

            break;
    }
}

// A file that cannot be opened is passed over.
async Task QueueNext(AudioEngine engine)
{
    while (upcoming.TryDequeue(out var next))
    {
        try
        {
            await engine.SetNextAsync(AudioSource.FromFile(next), crossfade);
            return;
        }
        catch (Exception exception) when (exception is IOException or AudioBackendException)
        {
            messages.Enqueue($"error: {exception.Message}");
        }
    }
}

void Toggle(AudioEngine engine, int index)
{
    if (active[index] is { } registration)
    {
        registration.Dispose();
        active[index] = null;
    }
    else
    {
        // A new instance each time: the engine owns a registered processor and disposes it once removed.
        active[index] = engine.Pipeline.Register(effects[index].Stage, effects[index].Create());
    }
}

// The device buffer is the larger part of the delay between the engine and the ear.
static string Output(AudioEngine engine) => engine.CurrentDevice is { } device
    ? $"output: {device.Name}{(device.IsDefault ? " (system default)" : "")}, device buffer "
        + $"{engine.GetDiagnostics().DeviceBuffer.TotalMilliseconds:0} ms"
    : "no output device";

void WriteLine(string text)
{
    Console.Write($"\r{new string(' ', width)}\r");
    Console.WriteLine(text);
    width = 0;
}

// One line, rewritten in place: it is cut to the window, since a wrapped line cannot be rewritten.
void WriteStatus(AudioEngine engine)
{
    var diagnostics = engine.GetDiagnostics();
    var names = string.Join(' ', effects.Where((_, i) => active[i] is not null).Select(effect => effect.Name));
    var line = string.Create(
        CultureInfo.InvariantCulture,
        $"{engine.State.ToString().ToLowerInvariant(),-7} {Time(engine.Position)}/{(engine.Duration is { } d ? Time(d) : "?")}"
        + $" vol {engine.Volume * 100:0}% speed {engine.Speed:0.00}x{(engine.KeepPitch ? " keep pitch" : "")} pitch {engine.PitchShift:+0;-0;0} [{names}]"
        + $" | underruns {diagnostics.Underruns} late {diagnostics.LateCallbacks}"
        + $" gap {diagnostics.LongestCallbackGap.TotalMilliseconds:0} cb {diagnostics.LongestCallback.TotalMilliseconds:0.0}"
        + $" buf {diagnostics.Buffered.TotalMilliseconds:0} ms"
        + $"{(diagnostics.BypassedProcessors > 0 ? $" bypassed {diagnostics.BypassedProcessors}" : "")}");

    if (!Console.IsOutputRedirected)
    {
        line = line[..Math.Min(line.Length, Math.Max(0, Console.WindowWidth - 1))];
        Console.Write($"\r{line.PadRight(width)}");
        width = line.Length;
    }
}

static string Time(TimeSpan time) => $"{(int)time.TotalMinutes}:{time.Seconds:00}";
