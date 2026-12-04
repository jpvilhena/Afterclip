using System.Runtime.InteropServices;
using Afterclip.Core;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using Windows.Graphics.Capture;
using static Vortice.MediaFoundation.MediaFactory;
using ResultCode = Vortice.MediaFoundation.ResultCode;

namespace Afterclip.Windows.Encoding;

public sealed class MfVideoEncoder : IDisposable
{
    private static readonly Guid VideoProcessorClass = new("88753b26-5b24-49bd-b2e7-0c445c78c982");
    private static readonly Guid EncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid DisableFrameRateConversion = new("2c0afa19-7a97-4d5a-9ee8-16d4fc518d8c");
    private static readonly Guid CodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private readonly EncodingPreset preset;
    private readonly AvcBitstream bitstream = new();
    private readonly IMFDXGIDeviceManager manager;
    private readonly IMFTransform processor;
    private readonly IMFActivate activation;
    private readonly IMFTransform encoder;
    private readonly IMFMediaEventGenerator? events;
    private readonly IMFSample? encoderOutput;
    private readonly long frameDuration;
    private bool disposed;
    private long nextKeyFrame = TimeSpan.TicksPerSecond * 2;
    private readonly uint encoderInputStream;
    private readonly uint encoderOutputStream;

    public MfVideoEncoder(Direct3D11CaptureFrame firstFrame, EncodingPreset preset)
    {
        double scale = Math.Min((double)preset.Width / firstFrame.ContentSize.Width,
            (double)preset.Height / firstFrame.ContentSize.Height);
        Width = Math.Max(2, (int)(firstFrame.ContentSize.Width * scale) & ~1);
        Height = Math.Max(2, (int)(firstFrame.ContentSize.Height * scale) & ~1);
        this.preset = preset;
        frameDuration = TimeSpan.TicksPerSecond / preset.FramesPerSecond;
        MFStartup(false).CheckError();
        try
        {
            using var texture = SurfaceAccess.Open(firstFrame.Surface);
            using var device = texture.Device;
            using var multithread = device.QueryInterface<ID3D11Multithread>();
            multithread.SetMultithreadProtected(true);
            manager = MFCreateDXGIDeviceManager();
            manager.ResetDevice(device).CheckError();

            processor = CreateProcessor(firstFrame.ContentSize.Width, firstFrame.ContentSize.Height);
            bool hardware = preset.Encoder == EncoderImplementation.MediaFoundationHardware;
            using var activations = MFTEnumEx(EncoderCategory, hardware ? 4u : 1u,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 },
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 });
            activation = activations.FirstOrDefault()
                ?? throw new InvalidOperationException(hardware
                    ? "Hardware H.264 encoding is unavailable. Select the CPU preset."
                    : "The Media Foundation software H.264 encoder is unavailable.");

            // The collection releases its enumeration references at the end of this scope.
            Marshal.AddRef(activation.NativePointer);
            activation = new IMFActivate(activation.NativePointer);
            encoder = activation.ActivateObject<IMFTransform>();
            if (hardware)
            {
                using var attributes = encoder.Attributes;
                attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
                encoder.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)manager.NativePointer);
                events = encoder.QueryInterface<IMFMediaEventGenerator>();
            }
            ConfigureCodec(encoder, preset.FramesPerSecond);
            (encoderInputStream, encoderOutputStream) = StreamIds(encoder);
            using var outputType = VideoType(VideoFormatGuids.H264, Width, Height);
            outputType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)preset.BitsPerSecond);
            outputType.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66u); // Baseline excludes B-pictures.
            encoder.SetOutputType((int)encoderOutputStream, outputType, 0);
            using var inputType = VideoType(VideoFormatGuids.NV12, Width, Height);
            encoder.SetInputType((int)encoderInputStream, inputType, 0);

            var info = encoder.GetOutputStreamInfo((int)encoderOutputStream);
            if ((info.Flags & 0x300) == 0)
            {
                encoderOutput = MFCreateSample();
                using var buffer = MFCreateMemoryBuffer(info.Size);
                encoderOutput.AddBuffer(buffer);
            }
            Start(encoder);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int Width { get; }
    public int Height { get; }
    public ReadOnlyMemory<byte> Configuration => bitstream.Configuration;

    public async ValueTask EncodeAsync(Direct3D11CaptureFrame frame, long timestamp,
        Action<EncodedSample> output, CancellationToken cancellationToken)
    {
        if (events != null)
            await WaitForInputAsync(output, cancellationToken).ConfigureAwait(false);

        using var texture = SurfaceAccess.Open(frame.Surface);
        using var input = MFCreateSample();
        using var surface = MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, texture, 0, false);
        input.AddBuffer(surface);
        input.SampleTime = timestamp;
        input.SampleDuration = frameDuration;
        processor.ProcessInput(0, input, 0);
        using var converted = ReadOutput(processor, 0, null)
            ?? throw new InvalidOperationException("The GPU video processor did not return a frame.");

        if (timestamp >= nextKeyFrame)
        {
            SetCodecValue(encoder, ForceKeyFrame, 19, 1);
            nextKeyFrame = timestamp + TimeSpan.TicksPerSecond * 2;
        }

        if (events != null)
        {
            encoder.ProcessInput((int)encoderInputStream, converted, 0);
            return;
        }

        using var gpuBuffer = converted.ConvertToContiguousBuffer();
        using var memorySample = CopyToSystemMemory(gpuBuffer, timestamp);
        encoder.ProcessInput((int)encoderInputStream, memorySample, 0);
        while (ReadEncoded(output))
        {
        }
    }

    private async ValueTask WaitForInputAsync(Action<EncodedSample> output, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IMFMediaEvent pending;
            try
            {
                pending = events!.GetEvent(1); // MF_EVENT_FLAG_NO_WAIT
            }
            catch (SharpGenException error) when (error.ResultCode == ResultCode.NoEventsAvailable)
            {
                await Task.Delay(2, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (pending)
            {
                pending.Status.CheckError();
                if (pending.EventType == MediaEventTypes.TransformNeedInput)
                    return;
                if (pending.EventType == MediaEventTypes.TransformHaveOutput)
                    ReadEncoded(output);
            }
        }
    }

    private unsafe bool ReadEncoded(Action<EncodedSample> output)
    {
        var result = ReadOutput(encoder, (int)encoderOutputStream, encoderOutput);
        if (result == null)
            return false;
        try
        {
            using var buffer = result.ConvertToContiguousBuffer();
            buffer.Lock(out nint address, out _, out int size);
            EncodedSample? sample;
            try
            {
                sample = bitstream.Convert(new ReadOnlySpan<byte>((void*)address, size), result.SampleTime, frameDuration);
            }
            finally
            {
                buffer.Unlock();
            }
            if (sample != null)
                output(sample);
            return true;
        }
        finally
        {
            if (!ReferenceEquals(result, encoderOutput))
                result.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOutput
    {
        public int StreamId;
        public nint Sample;
        public int Status;
        public nint Events;
    }

    internal static unsafe IMFSample? ReadOutput(IMFTransform transform, int streamId, IMFSample? provided)
    {
        nint callerSample = provided?.NativePointer ?? 0;
        var buffer = new NativeOutput { StreamId = streamId, Sample = callerSample };
        var process = (delegate* unmanaged[Stdcall]<nint, int, int, NativeOutput*, int*, int>)(*(nint**)transform.NativePointer)[25];
        int status;
        var result = new Result(process(transform.NativePointer, 0, 1, &buffer, &status));
        if (buffer.Events != 0)
            Marshal.Release(buffer.Events);
        if (result == ResultCode.TransformNeedMoreInput)
            return null;
        if (result == ResultCode.TransformStreamChange)
        {
            using var updated = transform.GetOutputAvailableType(streamId, 0);
            transform.SetOutputType(streamId, updated, 0);
            return ReadOutput(transform, streamId, provided);
        }
        result.CheckError();
        return buffer.Sample == callerSample ? provided : new IMFSample(buffer.Sample);
    }

    private IMFTransform CreateProcessor(int width, int height)
    {
        var processor = new IMFTransform(ActivateCom(VideoProcessorClass, typeof(IMFTransform).GUID));
        try
        {
            using var attributes = processor.Attributes;
            attributes.Set(DisableFrameRateConversion, 1u);
            processor.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)manager.NativePointer);
            using var input = VideoType(VideoFormatGuids.Argb32, width, height);
            processor.SetInputType(0, input, 0);
            using var output = VideoType(VideoFormatGuids.NV12, Width, Height);
            processor.SetOutputType(0, output, 0);
            Start(processor);
            return processor;
        }
        catch
        {
            processor.Dispose();
            throw;
        }
    }

    private IMFMediaType VideoType(Guid subtype, int width, int height)
    {
        var type = MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, subtype);
        type.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)width << 32) | (uint)height);
        type.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)(uint)preset.FramesPerSecond << 32) | 1u);
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1u);
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
        return type;
    }

    private static (uint Input, uint Output) StreamIds(IMFTransform transform)
    {
        int[] input = new int[1], output = new int[1];
        try
        {
            transform.GetStreamIDs(1, input, 1, output);
        }
        catch (SharpGenException error) when (error.ResultCode.Code == unchecked((int)0x80004001))
        {
            // E_NOTIMPL indicates implicit zero-based stream identifiers.
        }
        return ((uint)input[0], (uint)output[0]);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct CodecValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Value;
    }

    private static void ConfigureCodec(IMFTransform transform, int framesPerSecond)
    {
        SetCodecValue(transform, LowLatency, 11, ushort.MaxValue);
        SetCodecValue(transform, GopSize, 19, (uint)framesPerSecond * 2);
    }

    private static unsafe void SetCodecValue(IMFTransform transform, Guid key, ushort type, uint data)
    {
        Guid iid = CodecApi;
        if (Marshal.QueryInterface(transform.NativePointer, in iid, out nint api) < 0)
            return;
        try
        {
            var set = (delegate* unmanaged[Stdcall]<nint, Guid*, CodecValue*, int>)(*(nint**)api)[9];
            var value = new CodecValue { Type = type, Value = data };
            _ = set(api, &key, &value);
        }
        finally
        {
            Marshal.Release(api);
        }
    }

    private static void Start(IMFTransform transform)
    {
        transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
    }

    private unsafe IMFSample CopyToSystemMemory(IMFMediaBuffer source, long timestamp)
    {
        int bytes = checked(Width * Height * 3 / 2);
        using var destination = MFCreateMemoryBuffer(bytes);
        using var image = source.QueryInterface<IMF2DBuffer>();
        destination.Lock(out nint address, out _, out _);
        try
        {
            var copy = (delegate* unmanaged[Stdcall]<nint, nint, uint, int>)(*(nint**)image.NativePointer)[8];
            Marshal.ThrowExceptionForHR(copy(image.NativePointer, address, (uint)bytes));
        }
        finally
        {
            destination.Unlock();
        }
        destination.CurrentLength = bytes;
        var sample = MFCreateSample();
        sample.AddBuffer(destination);
        sample.SampleTime = timestamp;
        sample.SampleDuration = frameDuration;
        return sample;

    }

    private static nint ActivateCom(Guid clsid, Guid iid)
    {
        Marshal.ThrowExceptionForHR(CoCreateInstance(clsid, 0, 1, iid, out nint result));
        return result;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        events?.Dispose();
        encoderOutput?.Dispose();
        activation?.ShutdownObject();
        encoder?.Dispose();
        activation?.Dispose();
        processor?.Dispose();
        manager?.Dispose();
        MFShutdown();
    }
}
