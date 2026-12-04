using Afterclip.Core;
using Afterclip.Core.Export;
using Afterclip.Windows.Capture;
using Afterclip.Windows.Audio;
using Afterclip.Windows.Encoding;
using Windows.Graphics.Capture;
using System.Runtime.InteropServices;

namespace Afterclip.Windows;

public enum RecorderState { Paused, Disarming, Starting, Armed, Interrupted, Failed }
public sealed record RecorderStatus(RecorderState State, string Message, TimeSpan Available, long DroppedFrames);

public interface IReplayRecorder
{
    ReplayMethod Method { get; }
    RecorderStatus Status { get; }
    void Arm(CaptureSource source, EncodingPreset preset, int seconds, bool microphone);
    Task PauseAsync();
    void Clear();
    Task<string?> SaveAsync(string directory);
}

public sealed class Recorder : IReplayRecorder
{
    private const long ReplayByteLimit = 160L * 1024 * 1024;
    private readonly object gate = new();
    private readonly SemaphoreSlim saveGate = new(1);
    private readonly EncodedReplay replay = new(TimeSpan.FromSeconds(30), ReplayByteLimit);
    private StreamFormat? format;
    private string clipName = "Desktop";
    private RecorderState state = RecorderState.Paused;
    private string message = "Paused";
    private long droppedFrames;
    private CancellationTokenSource? cancellation;
    private Task? captureTask;
    private Task? disarmTask;

    public ReplayMethod Method => ReplayMethod.EncodedMemory;

    public RecorderStatus Status
    {
        get
        {
            lock (gate)
                return new RecorderStatus(state, message, replay.Available, droppedFrames);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            replay.Reset();
            format = null;
        }
    }

    public void Arm(CaptureSource source, EncodingPreset preset, int seconds, bool microphone)
    {
        lock (gate)
        {
            if (disarmTask != null || captureTask is { IsCompleted: false })
                return;

            cancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            state = RecorderState.Starting;
            message = "Starting capture";
            droppedFrames = 0;
            var token = cancellation.Token;
            captureTask = Task.Run(() => RunAsync(source, preset, seconds, microphone, token));
        }
    }

    public Task PauseAsync()
    {
        lock (gate)
        {
            if (disarmTask != null)
                return disarmTask;

            state = RecorderState.Disarming;
            message = "Disarming…";
            var capture = captureTask;
            var stop = cancellation;
            return disarmTask = Task.Run(async () =>
            {
                if (stop != null)
                    await stop.CancelAsync().ConfigureAwait(false);
                if (capture != null)
                    await capture.ConfigureAwait(false);

                await saveGate.WaitAsync().ConfigureAwait(false);
                lock (gate)
                {
                    replay.Reset();
                    format = null;
                    droppedFrames = 0;
                    stop?.Dispose();
                    cancellation = null;
                    captureTask = null;
                    state = RecorderState.Paused;
                    message = "Disarmed";
                    saveGate.Release();
                    disarmTask = null;
                }
            });
        }
    }

    public async Task<string?> SaveAsync(string directory)
    {
        if (!await saveGate.WaitAsync(0).ConfigureAwait(false))
            return null;

        try
        {
            DateTimeOffset savedAt = DateTimeOffset.Now;
            ReplaySnapshot? snapshot;
            StreamFormat? streamFormat;
            string source;
            lock (gate)
            {
                if (disarmTask != null)
                    return null;
                snapshot = replay.TrySnapshot();
                streamFormat = format;
                source = clipName;
            }

            using (snapshot)
            {
                if (snapshot == null || streamFormat == null)
                    return null;
                return await Task.Run(() => ClipExporter.Save(directory, source, savedAt, snapshot, streamFormat)).ConfigureAwait(false);
            }
        }
        finally
        {
            saveGate.Release();
        }
    }

    private async Task RunAsync(CaptureSource source, EncodingPreset preset, int seconds, bool microphone, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!CaptureSources.IsAvailable(source))
                {
                    SetStatus(RecorderState.Interrupted, "Waiting for the selected source");
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    if (CaptureSources.IsAvailable(source))
                        continue;
                    var matches = CaptureSources.List(source.Mode).Where(item => item.Identity == source.Identity).Take(2).ToArray();
                    if (matches.Length == 1)
                        source = matches[0];
                    continue;
                }

                try
                {
                    await CaptureAsync(source, preset, seconds, microphone, token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is SourceInterruptedException ||
                    (error is COMException or InvalidOperationException && !CaptureSources.IsAvailable(source)))
                {
                    SetStatus(RecorderState.Interrupted, error.Message);
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            string explanation = preset.Encoder == EncoderImplementation.MediaFoundationHardware
                ? "Hardware capture failed. Try the CPU preset."
                : "Capture failed.";
            SetStatus(RecorderState.Failed, $"{explanation} {error.Message}");
        }
    }

    private async Task CaptureAsync(CaptureSource source, EncodingPreset preset, int seconds, bool microphone, CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var watch = WatchSourceAsync(source, session);
        try
        {
            await CaptureSessionAsync(source, preset, seconds, microphone, session.Token).ConfigureAwait(false);
            session.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && session.IsCancellationRequested)
        {
            throw new SourceInterruptedException("The selected source is unavailable.");
        }
        finally
        {
            session.Cancel();
            await watch.ConfigureAwait(false);
        }
    }

    private static async Task WatchSourceAsync(CaptureSource source, CancellationTokenSource session)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(session.Token).ConfigureAwait(false))
            {
                if (!CaptureSources.IsAvailable(source))
                {
                    session.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested)
        {
        }
    }

    private async Task CaptureSessionAsync(CaptureSource source, EncodingPreset preset, int seconds, bool microphone, CancellationToken token)
    {
        using var capture = new GraphicsCapture(source, preset.FramesPerSecond);
        using var firstFrameTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        firstFrameTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var first = await ReadFrameAsync(capture, firstFrameTimeout.Token).ConfigureAwait(false);
        firstFrameTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
        using var encoder = new MfVideoEncoder(first, preset);
        long origin = first.SystemRelativeTime.Ticks;
        long minimumSpacing = (TimeSpan.TicksPerSecond / preset.FramesPerSecond) * 3 / 4;
        bool started = false;
        string? audioWarning = null;
        using var audioCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var audio = Task.Run(CaptureAudioAsync);
        Direct3D11CaptureFrame? latest = null;
        try
        {
            await EncodeAsync(first, 0).ConfigureAwait(false);
            long lastTimestamp = 0;
            using var clock = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
            var tick = clock.WaitForNextTickAsync(token).AsTask();
            var next = capture.Frames.WaitToReadAsync(token).AsTask();
            while (!token.IsCancellationRequested)
            {
                await Task.WhenAny(next, tick).ConfigureAwait(false);
                if (next.IsCompleted)
                {
                    await RequireFramesAsync(next, token).ConfigureAwait(false);
                    if (capture.Frames.TryRead(out var frame))
                    {
                        if (latest == null)
                            first.Dispose();
                        else
                            latest.Dispose();
                        latest = frame;
                        long timestamp = frame.SystemRelativeTime.Ticks - origin;
                        if (timestamp - lastTimestamp >= minimumSpacing)
                        {
                            await EncodeAsync(frame, timestamp).ConfigureAwait(false);
                            lastTimestamp = timestamp;
                        }
                    }
                    next = capture.Frames.WaitToReadAsync(token).AsTask();
                }

                if (tick.IsCompleted)
                {
                    await tick.ConfigureAwait(false);
                    // WGC can stop delivering frames while the pixels are unchanged.
                    // A sparse refresh keeps video and audio on the same wall-clock timeline.
                    long timestamp = Vortice.MediaFoundation.MediaFactory.MFGetSystemTime() - origin;
                    if (timestamp - lastTimestamp >= TimeSpan.TicksPerSecond / 4)
                    {
                        await EncodeAsync(latest ?? first, timestamp).ConfigureAwait(false);
                        lastTimestamp = timestamp;
                    }
                    tick = clock.WaitForNextTickAsync(token).AsTask();
                }
            }
        }
        finally
        {
            latest?.Dispose();
            audioCancellation.Cancel();
            await audio.ConfigureAwait(false);
        }

        async Task CaptureAudioAsync()
        {
            try
            {
                await AudioMixCapture.RunAsync(source, microphone, origin, sample =>
                {
                    lock (gate)
                    {
                        if (started && disarmTask == null)
                            replay.AddAudio(sample);
                    }
                }, audioCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (audioCancellation.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    audioWarning = $"Audio stopped. {error.Message}";
                    if (started)
                        message = $"Armed · {source.Label} · {audioWarning}";
                }
            }
        }

        async ValueTask EncodeAsync(Direct3D11CaptureFrame frame, long timestamp)
        {
            await encoder.EncodeAsync(frame, timestamp, sample =>
            {
                lock (gate)
                {
                    if (disarmTask != null)
                        return;
                    if (!started)
                    {
                        if (!sample.KeyFrame)
                            return;
                        replay.Reset(TimeSpan.FromSeconds(seconds));

                        format = new StreamFormat(encoder.Width, encoder.Height, encoder.Configuration,
                            MfAacEncoder.SampleRate, MfAacEncoder.Channels, MfAacEncoder.Configuration);
                        clipName = source.ClipName;
                        state = RecorderState.Armed;
                        message = audioWarning == null ? $"Armed · {source.Label}" : $"Armed · {source.Label} · {audioWarning}";
                        started = true;
                    }

                    replay.AddVideo(sample);
                    droppedFrames = capture.DroppedFrames;
                }
            }, token).ConfigureAwait(false);
        }
    }

    private static async Task RequireFramesAsync(Task<bool> frames, CancellationToken token)
    {
        try
        {
            if (await frames.ConfigureAwait(false))
                return;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            throw new SourceInterruptedException(error.Message);
        }
        throw new SourceInterruptedException("Capture was interrupted.");
    }

    private static async ValueTask<Direct3D11CaptureFrame> ReadFrameAsync(
        GraphicsCapture capture, CancellationToken token)
    {
        try
        {
            return await capture.Frames.ReadAsync(token).ConfigureAwait(false);
        }
        catch (System.Threading.Channels.ChannelClosedException error)
        {
            throw new SourceInterruptedException(error.InnerException?.Message ?? "Capture was interrupted.");
        }
    }

    private void SetStatus(RecorderState newState, string text)
    {
        lock (gate)
        {
            if (disarmTask != null)
                return;
            state = newState;
            message = text;
        }
    }

    private sealed class SourceInterruptedException(string message) : Exception(message);
}
