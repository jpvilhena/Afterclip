using Afterclip.Core;
using Afterclip.Core.Export;
using Afterclip.Windows.Capture;
using Afterclip.Windows.Audio;
using Afterclip.Windows.Encoding;
using Windows.Graphics.Capture;
using System.Runtime.InteropServices;

namespace Afterclip.Windows;

public enum RecorderState { Paused, Starting, Armed, Interrupted, Failed }
public sealed record RecorderStatus(RecorderState State, string Message, TimeSpan Available, long DroppedFrames);

public sealed class Recorder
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
        if (captureTask is { IsCompleted: false })
            return;

        cancellation?.Dispose();
        cancellation = new CancellationTokenSource();
        lock (gate)
        {
            state = RecorderState.Starting;
            message = "Starting capture";
            droppedFrames = 0;
        }
        var token = cancellation.Token;
        captureTask = Task.Run(() => RunAsync(source, preset, seconds, microphone, token));
    }

    public async Task PauseAsync()
    {
        cancellation?.Cancel();
        if (captureTask != null)
            await captureTask.ConfigureAwait(false);
        cancellation?.Dispose();
        cancellation = null;
        SetStatus(RecorderState.Paused, "Paused");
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
        using var capture = new GraphicsCapture(source, preset.FramesPerSecond);
        using var first = await ReadFrameAsync(capture, source, token).ConfigureAwait(false);
        using var encoder = new MfVideoEncoder(first, preset);
        long origin = first.SystemRelativeTime.Ticks;
        bool started = false;
        string? audioWarning = null;
        using var audioCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var audio = Task.Run(CaptureAudioAsync);
        try
        {
            await EncodeAsync(first).ConfigureAwait(false);
            first.Dispose();

            long nextSourceCheck = Environment.TickCount64 + 500;
            while (!token.IsCancellationRequested)
            {
                if (Environment.TickCount64 >= nextSourceCheck)
                {
                    if (!CaptureSources.IsAvailable(source))
                        throw new SourceInterruptedException("The selected source is unavailable.");
                    nextSourceCheck = Environment.TickCount64 + 500;
                }

                using var frame = await ReadFrameAsync(capture, source, token).ConfigureAwait(false);
                await EncodeAsync(frame).ConfigureAwait(false);
            }
        }
        finally
        {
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
                        if (started)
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

        async ValueTask EncodeAsync(Direct3D11CaptureFrame frame)
        {
            await encoder.EncodeAsync(frame, frame.SystemRelativeTime.Ticks - origin, sample =>
            {
                lock (gate)
                {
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

    private static async ValueTask<Direct3D11CaptureFrame> ReadFrameAsync(
        GraphicsCapture capture, CaptureSource source, CancellationToken token)
    {
        if (capture.Frames.TryRead(out var available))
            return available;

        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1000);
            try
            {
                return await capture.Frames.ReadAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (System.Threading.Channels.ChannelClosedException error)
            {
                throw new SourceInterruptedException(error.InnerException?.Message ?? "Capture was interrupted.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                if (!CaptureSources.IsAvailable(source))
                    throw new SourceInterruptedException("The selected source is unavailable.");

            }
        }
    }

    private void SetStatus(RecorderState newState, string text)
    {
        lock (gate)
        {
            state = newState;
            message = text;
        }
    }

    private sealed class SourceInterruptedException(string message) : Exception(message);
}
