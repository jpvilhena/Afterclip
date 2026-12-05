using System.Runtime.InteropServices;
using Afterclip.Core;
using Afterclip.Windows.Capture;
using Afterclip.Windows.Encoding;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Afterclip.Windows.Audio;

internal static class AudioMixCapture
{
    private const int SampleRate = MfAacEncoder.SampleRate;
    private const int Channels = MfAacEncoder.Channels;
    private const int Block = MfAacEncoder.FramesPerPacket;
    private const int RingFrames = SampleRate / 2;
    private const int MixDelayFrames = SampleRate * 80 / 1000;
    private const AudioClientStreamFlags Convert = AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;

    public static async Task RunAsync(CaptureSource source, bool microphone, long origin,
        Action<EncodedSample> add, CancellationToken token)
    {
        using var encoder = new MfAacEncoder();
        using var devices = new MMDeviceEnumerator();
        var notifications = new EndpointChanges();
        Marshal.ThrowExceptionForHR(devices.RegisterEndpointNotificationCallback(notifications));
        var inputs = new Dictionary<string, Input>(StringComparer.OrdinalIgnoreCase);
        Input? application = null;
        var ring = new int[RingFrames * Channels];
        var output = new short[Block * Channels];
        long cursor = 0;

        try
        {
            if (source.Mode == CaptureMode.Application)
            {
                AudioClient client = await ProcessLoopback.OpenAsync(source.ProcessId).ConfigureAwait(false);
                application = new Input(client, true, processLoopback: true);
            }

            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            while (!token.IsCancellationRequested)
            {
                if (notifications.Consume())
                    RefreshEndpoints(devices, inputs, source.Mode == CaptureMode.Display, microphone);

                long now = FramesSinceOrigin(origin);
                if (now - cursor > RingFrames - Block)
                {
                    Array.Clear(ring);
                    do
                    {
                        EmitBlock(encoder, ring, output, ref cursor, add);
                    } while (now - cursor > RingFrames - Block && !token.IsCancellationRequested);
                }
                if (application != null)
                    Mix(application, ring, cursor, origin, now);
                foreach (var input in inputs.Values)
                {
                    try { Mix(input, ring, cursor, origin, now); }
                    catch (COMException)
                    {
                        input.Failed = true;
                        notifications.Mark();
                    }
                }

                while (now - cursor >= MixDelayFrames + Block)
                    EmitBlock(encoder, ring, output, ref cursor, add);

                if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    return;
            }
        }
        finally
        {
            devices.UnregisterEndpointNotificationCallback(notifications);
            application?.Dispose();
            foreach (var input in inputs.Values)
                input.Dispose();
        }
    }

    private static void RefreshEndpoints(MMDeviceEnumerator devices, Dictionary<string, Input> inputs,
        bool playback, bool microphone)
    {
        var desired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (playback)
        {
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                    AddEndpoint(device, true);
            }
        }
        if (microphone && devices.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
        {
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            AddEndpoint(device, false);
        }

        foreach (string id in inputs.Keys.Where(id => !desired.Contains(id)).ToArray())
        {
            inputs[id].Dispose();
            inputs.Remove(id);
        }

        void AddEndpoint(MMDevice device, bool loopback)
        {
            string id = device.ID;
            desired.Add(id);
            if (inputs.TryGetValue(id, out var existing))
            {
                if (!existing.Failed)
                    return;
                existing.Dispose();
                inputs.Remove(id);
            }

            try { inputs.Add(id, new Input(device.AudioClient, loopback)); }
            catch (COMException) { /* An endpoint can disappear between enumeration and activation. */ }
        }
    }

    private static unsafe void Mix(Input input, int[] mix, long cursor, long origin, long now)
    {
        while (input.Capture.GetNextPacketSize() > 0)
        {
            nint data = input.Capture.GetBuffer(out int count, out var flags, out long deviceFrame, out long qpc);
            try
            {
                if (count == 0)
                    continue;
                long? clockFrame = (flags & AudioClientBufferFlags.TimestampError) != 0 || qpc <= 0
                    ? null
                    : (long)Math.Round((qpc - origin) * (double)SampleRate / TimeSpan.TicksPerSecond);
                long start = input.Timeline.Place(count, deviceFrame, clockFrame, now,
                    (flags & AudioClientBufferFlags.DataDiscontinuity) != 0, out long firstUnmixedFrame);
                if ((flags & AudioClientBufferFlags.Silent) != 0 || data == 0)
                    continue;
                long from = Math.Max(cursor, firstUnmixedFrame);
                long until = Math.Min(cursor + RingFrames, start + count);
                var samples = new ReadOnlySpan<short>((void*)data, count * Channels);
                for (long frame = from; frame < until; frame++)
                {
                    int source = (int)(frame - start) * Channels;
                    int destination = (int)(frame % RingFrames) * Channels;
                    mix[destination] += samples[source];
                    mix[destination + 1] += samples[source + 1];
                }
            }
            finally
            {
                input.Capture.ReleaseBuffer(count);
            }
        }
    }

    private static void EmitBlock(MfAacEncoder encoder, int[] ring, short[] output,
        ref long cursor, Action<EncodedSample> add)
    {
        for (int index = 0; index < output.Length; index++)
        {
            int slot = (int)((cursor * Channels + index) % ring.Length);
            output[index] = (short)Math.Clamp(ring[slot], short.MinValue, short.MaxValue);
            ring[slot] = 0;
        }

        long time = cursor * TimeSpan.TicksPerSecond / SampleRate;
        cursor += Block;
        long end = cursor * TimeSpan.TicksPerSecond / SampleRate;
        encoder.Encode(output, time, end - time, add);
    }

    private static long FramesSinceOrigin(long origin) =>
        (Vortice.MediaFoundation.MediaFactory.MFGetSystemTime() - origin) * SampleRate / TimeSpan.TicksPerSecond;

    private sealed class Input : IDisposable
    {
        private readonly AudioClient client;
        public AudioCaptureClient Capture { get; }
        public AudioPacketTimeline Timeline { get; } = new(SampleRate);
        public bool Failed { get; set; }

        public Input(AudioClient client, bool loopback, bool processLoopback = false)
        {
            this.client = client;
            try
            {
                var flags = loopback ? AudioClientStreamFlags.Loopback : AudioClientStreamFlags.None;
                client.Initialize(AudioClientShareMode.Shared, flags | (processLoopback ? 0 : Convert),
                    1_000_000, 0, new WaveFormat(SampleRate, 16, Channels), Guid.Empty);
                Capture = client.AudioCaptureClient;
                client.Start();
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try { client.Stop(); }
            catch (COMException) { /* The endpoint was disconnected. */ }
            client.Dispose();
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class EndpointChanges : IMMNotificationClient
    {
        private int changed = 1;
        public void Mark() => Interlocked.Exchange(ref changed, 1);
        public bool Consume() => Interlocked.Exchange(ref changed, 0) != 0;
        public void OnDeviceStateChanged(string id, DeviceState state) => Mark();
        public void OnDeviceAdded(string id) => Mark();
        public void OnDeviceRemoved(string id) => Mark();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id) => Mark();
        public void OnPropertyValueChanged(string id, PropertyKey key) { }
    }
}
