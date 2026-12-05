using System.Threading.Channels;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace Afterclip.Windows.Capture;

public sealed class GraphicsCapture : IDisposable
{
    private readonly IDirect3DDevice device;
    private readonly Direct3D11CaptureFramePool pool;
    private readonly GraphicsCaptureSession session;
    private readonly GraphicsCaptureItem item;
    private readonly Channel<Direct3D11CaptureFrame> frames;
    private readonly long interval;
    private readonly int width;
    private readonly int height;
    private long nextFrame;
    private long lastFrame;
    private long droppedFrames;
    private int disposed;

    public GraphicsCapture(CaptureSource source, int framesPerSecond)
    {
        if (framesPerSecond <= 0 || framesPerSecond > 30)
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        if (!GraphicsCaptureSession.IsSupported() || !CaptureSources.IsAvailable(source))
            throw new InvalidOperationException("The selected source is unavailable for graphics capture.");

        interval = TimeSpan.TicksPerSecond / framesPerSecond;
        item = GraphicsInterop.CreateItem(source);
        var initialSize = item.Size;
        width = initialSize.Width;
        height = initialSize.Height;
        if (width < 2 || height < 2)
            throw new InvalidOperationException("The selected source has no usable video area.");

        frames = Channel.CreateBounded<Direct3D11CaptureFrame>(
            new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest },
            frame =>
            {
                Interlocked.Increment(ref droppedFrames);
                frame.Dispose();
            });
        device = GraphicsInterop.CreateDevice();
        try
        {
            pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, initialSize);
            try
            {
                session = pool.CreateCaptureSession(item);
                try
                {
                    bool nativeFrameLimit = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)
                        && global::Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent(
                            "Windows.Graphics.Capture.GraphicsCaptureSession", "MinUpdateInterval");
                    if (nativeFrameLimit)
                        session.MinUpdateInterval = TimeSpan.FromTicks(interval - TimeSpan.TicksPerMillisecond);
                    item.Closed += OnClosed;
                    pool.FrameArrived += OnFrame;
                    TryDisableCaptureBorder(session);
                    session.StartCapture();
                }
                catch
                {
                    item.Closed -= OnClosed;
                    pool.FrameArrived -= OnFrame;
                    session.Dispose();
                    throw;
                }
            }
            catch
            {
                pool.Dispose();
                throw;
            }
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    private static void TryDisableCaptureBorder(GraphicsCaptureSession session)
    {
        try { session.IsBorderRequired = false; }
        catch (UnauthorizedAccessException)
        {
            // Windows retains its indicator until this app has borderless capture consent.
        }
    }

    public int Width => width;
    public int Height => height;
    public long DroppedFrames => Interlocked.Read(ref droppedFrames);
    public IDirect3DDevice Device => device;

    // The consumer owns each acquired frame and must dispose it when the GPU surface
    // is no longer in use. At most one frame waits in the channel.
    public ChannelReader<Direct3D11CaptureFrame> Frames => frames.Reader;

    private void OnClosed(GraphicsCaptureItem sender, object args) =>
        frames.Writer.TryComplete(new InvalidOperationException("The selected capture source closed."));

    private void OnFrame(Direct3D11CaptureFramePool sender, object args)
    {
        Direct3D11CaptureFrame? frame = null;
        try
        {
            frame = sender.TryGetNextFrame();
            if (frame == null)
                return;

            if (frame.ContentSize.Width != Width || frame.ContentSize.Height != Height)
            {
                frames.Writer.TryComplete(new InvalidOperationException("The capture source changed size."));
                return;
            }

            long timestamp = frame.SystemRelativeTime.Ticks;
            if (timestamp + TimeSpan.TicksPerMillisecond < nextFrame || timestamp - lastFrame < interval * 3 / 4)
                return;

            lastFrame = timestamp;
            // Advance on a fixed cadence so jitter around a frame boundary does not
            // turn a 60 Hz source into a 20 Hz recording.
            nextFrame = nextFrame == 0
                ? timestamp + interval
                : nextFrame + interval * (1 + Math.Max(0, (timestamp - nextFrame) / interval));
            if (frames.Writer.TryWrite(frame))
                frame = null;
        }
        catch (Exception error)
        {
            frames.Writer.TryComplete(error);
        }
        finally
        {
            frame?.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        frames.Writer.TryComplete();
        item.Closed -= OnClosed;
        pool.FrameArrived -= OnFrame;
        session.Dispose();
        pool.Dispose();
        while (frames.Reader.TryRead(out var remaining))
            remaining.Dispose();
        device.Dispose();
    }
}
