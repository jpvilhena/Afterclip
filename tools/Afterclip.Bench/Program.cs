using System.Diagnostics;
using System.Text.Json;
using Afterclip.Core;
using Afterclip.Windows;
using Afterclip.Windows.Capture;

if (args.Length is < 3 or > 4 || !int.TryParse(args[0], out int presetIndex) ||
    presetIndex < 0 || presetIndex >= EncodingPreset.LaunchPresets.Count ||
    !int.TryParse(args[1], out int seconds) || seconds is < 3 or > 300)
{
    Console.Error.WriteLine("Usage: Afterclip.Bench <preset: 0=1080p30, 1=720p30, 2=720p15 CPU> <seconds per phase> <output directory> [window title substring]");
    return 2;
}

var preset = EncodingPreset.LaunchPresets[presetIndex];
var mode = args.Length == 4 ? CaptureMode.Application : CaptureMode.Display;
var sources = CaptureSources.List(mode);
var source = mode == CaptureMode.Display ? sources.FirstOrDefault()
    : sources.FirstOrDefault(candidate => candidate.Label.Contains(args[3], StringComparison.OrdinalIgnoreCase));
if (source == null)
{
    Console.Error.WriteLine("The requested benchmark source is unavailable.");
    return 3;
}

using var process = Process.GetCurrentProcess();
var recorder = new Recorder();
Console.WriteLine(JsonSerializer.Serialize(new
{
    ProcessId = process.Id,
    Source = source.Label,
    Preset = preset.Label,
    LogicalProcessors = Environment.ProcessorCount
}));

await MeasureAsync("off");
recorder.Arm(source, preset, 30, true);
try
{
    var startup = Stopwatch.StartNew();
    while (recorder.Status.State == RecorderState.Starting && startup.Elapsed < TimeSpan.FromSeconds(15))
        await Task.Delay(100);

    if (recorder.Status.State != RecorderState.Armed)
    {
        Console.Error.WriteLine(recorder.Status.Message);
        return 4;
    }

    await MeasureAsync("armed");
    await MeasureAsync("saving", async () =>
    {
        var export = Stopwatch.StartNew();
        string clip = await recorder.SaveAsync(args[2]) ?? throw new InvalidOperationException("Replay was unavailable.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Clip = clip,
            ExportMilliseconds = export.Elapsed.TotalMilliseconds,
            Bytes = new FileInfo(clip).Length
        }));
    });
}
finally
{
    await recorder.PauseAsync();
}

return 0;

async Task MeasureAsync(string phase, Func<Task>? operation = null)
{
    process.Refresh();
    var cpu = process.TotalProcessorTime;
    var clock = Stopwatch.StartNew();
    long peakPrivate = process.PrivateMemorySize64;
    long peakWorking = process.WorkingSet64;
    long droppedBefore = recorder.Status.DroppedFrames;
    DateTimeOffset startedAt = DateTimeOffset.Now;
    Console.WriteLine(JsonSerializer.Serialize(new { PhaseStarted = phase, Start = startedAt }));
    Task? work = operation?.Invoke();

    do
    {
        await Task.Delay(operation == null ? 250 : 5);
        process.Refresh();
        peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
        peakWorking = Math.Max(peakWorking, process.WorkingSet64);
    } while (work is { IsCompleted: false } || (work == null && clock.Elapsed.TotalSeconds < seconds));

    if (work != null)
        await work;
    var status = recorder.Status;
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        Phase = phase,
        Start = startedAt,
        End = DateTimeOffset.Now,
        CpuCorePercent = 100 * (process.TotalProcessorTime - cpu).TotalMilliseconds / clock.Elapsed.TotalMilliseconds,
        PeakPrivateBytes = peakPrivate,
        PeakWorkingSetBytes = peakWorking,
        DroppedFrames = status.DroppedFrames - droppedBefore,
        ReplaySeconds = status.Available.TotalSeconds,
        status.Message
    }));
}
