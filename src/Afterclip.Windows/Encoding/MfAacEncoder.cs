using Afterclip.Core;
using Vortice.MediaFoundation;
using static Vortice.MediaFoundation.MediaFactory;

namespace Afterclip.Windows.Encoding;

internal sealed class MfAacEncoder : IDisposable
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int FramesPerPacket = 1024;
    private const int BytesPerFrame = Channels * sizeof(short);
    private const int Bitrate = 160_000;
    private static readonly Guid EncoderCategory = new("91c64bd0-f91e-4d8c-9276-db248279d975");
    private readonly IMFTransform transform;
    private readonly IMFActivate activation;
    private readonly IMFSample output;
    private bool disposed;

    public MfAacEncoder()
    {
        MFStartup(false).CheckError();
        try
        {
            using var activations = MFTEnumEx(EncoderCategory, 1,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Pcm },
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Audio, GuidSubtype = AudioFormatGuids.Aac });
            var candidate = activations.FirstOrDefault() ?? throw new InvalidOperationException("The AAC encoder is unavailable.");
            System.Runtime.InteropServices.Marshal.AddRef(candidate.NativePointer);
            activation = new IMFActivate(candidate.NativePointer);
            transform = activation.ActivateObject<IMFTransform>();
            using var pcm = CreateType(AudioFormatGuids.Pcm, SampleRate * BytesPerFrame);
            pcm.Set(MediaTypeAttributeKeys.AudioBlockAlignment, (uint)BytesPerFrame);
            transform.SetInputType(0, pcm, 0);
            using var aac = CreateType(AudioFormatGuids.Aac, Bitrate / 8);
            aac.Set(MediaTypeAttributeKeys.AacPayloadType, 0u);
            aac.Set(MediaTypeAttributeKeys.AacAudioProfileLevelIndication, 0x29u);
            transform.SetOutputType(0, aac, 0);

            output = MFCreateSample();
            var info = transform.GetOutputStreamInfo(0);
            using var memory = MFCreateMemoryBuffer(info.Size);
            output.AddBuffer(memory);
            transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
            transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static ReadOnlyMemory<byte> Configuration { get; } = new byte[] { 0x11, 0x90 }; // AAC-LC, 48 kHz, stereo

    public unsafe void Encode(ReadOnlySpan<short> pcm, long timestamp, long duration, Action<EncodedSample> add)
    {
        using var input = MFCreateSample();
        int size = pcm.Length * sizeof(short);
        using var memory = MFCreateMemoryBuffer(size);
        memory.Lock(out nint address, out _, out _);
        try { pcm.CopyTo(new Span<short>((void*)address, pcm.Length)); }
        finally { memory.Unlock(); }
        memory.CurrentLength = size;
        input.AddBuffer(memory);
        input.SampleTime = timestamp;
        input.SampleDuration = duration;
        transform.ProcessInput(0, input, 0);

        while (MfVideoEncoder.ReadOutput(transform, 0, output) is { } sample)
        {
            try
            {
                using var buffer = sample.GetBufferByIndex(0);
                buffer.Lock(out address, out _, out int length);
                try
                {
                    if (length > 0 && sample.SampleTime >= 0)
                        add(new EncodedSample(sample.SampleTime, sample.SampleDuration, false,
                            new ReadOnlySpan<byte>((void*)address, length)));
                }
                finally { buffer.Unlock(); }
            }
            finally
            {
                if (!ReferenceEquals(sample, output))
                    sample.Dispose();
            }
        }
    }

    private static IMFMediaType CreateType(Guid subtype, int bytesPerSecond)
    {
        var type = MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Audio);
        type.Set(MediaTypeAttributeKeys.Subtype, subtype);
        type.Set(MediaTypeAttributeKeys.AudioNumChannels, (uint)Channels);
        type.Set(MediaTypeAttributeKeys.AudioSamplesPerSecond, (uint)SampleRate);
        type.Set(MediaTypeAttributeKeys.AudioBitsPerSample, 16u);
        type.Set(MediaTypeAttributeKeys.AudioAvgBytesPerSecond, (uint)bytesPerSecond);
        return type;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        output?.Dispose();
        activation?.ShutdownObject();
        transform?.Dispose();
        activation?.Dispose();
        MFShutdown();
    }
}
