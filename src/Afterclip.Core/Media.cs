namespace Afterclip.Core;

public enum VideoCodec { H264 }
public enum AudioCodec { Aac }
public enum EncoderImplementation { MediaFoundationHardware, MediaFoundationSoftware }
public enum OutputContainer { Mp4 }
public enum ReplayMethod { EncodedMemory, EncodedDiskSegments, RawFrames }

public sealed record EncodingPreset(
    string Label, int Width, int Height, int FramesPerSecond, int BitsPerSecond,
    VideoCodec Codec, EncoderImplementation Encoder)
{
    public static IReadOnlyList<EncodingPreset> LaunchPresets { get; } = Array.AsReadOnly(new[]
    {
        new EncodingPreset("1080p30 · Hardware", 1920, 1080, 30, 8_000_000, VideoCodec.H264, EncoderImplementation.MediaFoundationHardware),
        new EncodingPreset("720p30 · Hardware", 1280, 720, 30, 4_000_000, VideoCodec.H264, EncoderImplementation.MediaFoundationHardware),
        new EncodingPreset("720p15 · CPU", 1280, 720, 15, 2_500_000, VideoCodec.H264, EncoderImplementation.MediaFoundationSoftware)
    });
}

public sealed record StreamFormat(
    int Width, int Height, ReadOnlyMemory<byte> AvcConfiguration,
    int SampleRate, int Channels, ReadOnlyMemory<byte> AacConfiguration);

public sealed class EncodedSample
{
    private readonly byte[] data;

    // The encoder may reuse its output buffer as soon as this constructor returns.
    public EncodedSample(long timestamp, long duration, bool keyFrame, ReadOnlySpan<byte> payload)
    {
        if (timestamp < 0 || duration <= 0 || timestamp > long.MaxValue - duration || payload.IsEmpty)
            throw new ArgumentException("Invalid encoded sample timing or payload.");

        Timestamp = timestamp;
        Duration = duration;
        KeyFrame = keyFrame;
        data = payload.ToArray();
    }

    // Timestamps and durations use 100 ns ticks on the capture session timeline.
    public long Timestamp { get; }
    public long Duration { get; }
    public long End => Timestamp + Duration;
    public bool KeyFrame { get; }
    public ReadOnlyMemory<byte> Data => data;
    internal long RetainedBytes => data.Length + 128L;
}
