namespace Afterclip.Windows.Audio;

internal sealed class AudioPacketTimeline(int sampleRate)
{
    private long nextFrame;
    private long nextDeviceFrame;
    private bool initialized;
    private bool devicePositionValid;

    public long Place(int count, long deviceFrame, long? clockFrame, long now, bool discontinuity,
        out long firstUnmixedFrame)
    {
        // The endpoint clock can jitter even when every sample arrived in order.
        // Count frames within a run and use the shared clock to anchor each run.
        bool deviceGap = clockFrame.HasValue && devicePositionValid
            && deviceFrame != nextDeviceFrame && (deviceFrame != 0 || discontinuity);
        bool clockGap = clockFrame is { } observed && Math.Abs(observed - nextFrame) >= sampleRate / 40;

        bool staleWithoutClock = !clockFrame.HasValue && nextFrame + count <= now - sampleRate / 2;
        long start = !initialized || clockGap || (discontinuity && deviceGap) || staleWithoutClock
            ? clockFrame ?? now - count
            : nextFrame;

        // A backward clock correction can overlap audio already mixed from this endpoint.
        firstUnmixedFrame = initialized ? Math.Max(start, nextFrame) : start;
        initialized = true;
        devicePositionValid = clockFrame.HasValue && deviceFrame != 0;
        nextDeviceFrame = deviceFrame + count;
        nextFrame = Math.Max(firstUnmixedFrame, start + count);
        return start;
    }
}
