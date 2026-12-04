namespace Afterclip.Core;

public sealed class EncodedReplay
{
    private readonly object gate = new();
    private readonly LinkedList<EncodedSample> video = new();
    private readonly LinkedList<EncodedSample> audio = new();
    private readonly Queue<long> keyFrames = new();
    private readonly long byteLimit;
    private long historyTicks;
    private long liveBytes;
    private HashSet<EncodedSample>? pinned;
    private long retiredBytes;

    public EncodedReplay(TimeSpan history, long byteLimit)
    {
        if (history <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(history));
        if (byteLimit <= 0)
            throw new ArgumentOutOfRangeException(nameof(byteLimit));

        historyTicks = history.Ticks;
        this.byteLimit = byteLimit;
    }

    public TimeSpan Available
    {
        get
        {
            lock (gate)
                return TimeSpan.FromTicks(video.Count == 0 ? 0 : video.Last!.Value.End - video.First!.Value.Timestamp);
        }
    }

    public void Reset(TimeSpan? history = null)
    {
        lock (gate)
        {
            if (history is { } duration)
            {
                if (duration <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(history));
                historyTicks = duration.Ticks;
            }

            TrimBefore(video, long.MaxValue);
            TrimBefore(audio, long.MaxValue);
            keyFrames.Clear();
            liveBytes = 0;
        }
    }

    public void AddVideo(EncodedSample sample)
    {
        lock (gate)
        {
            if (video.Count == 0 && !sample.KeyFrame)
                return;
            bool hasVideo = video.Count != 0;
            Append(video, sample);
            if (sample.KeyFrame && hasVideo)
                keyFrames.Enqueue(sample.Timestamp);

            long cutoff = sample.End - historyTicks;
            while (keyFrames.TryPeek(out long next) && next <= cutoff)
                EvictToNextKeyFrame();

            EnforceBudget();
        }
    }

    public void AddAudio(EncodedSample sample)
    {
        lock (gate)
        {
            if (video.First is null || sample.Timestamp < video.First.Value.Timestamp)
                return;

            Append(audio, sample);
            EnforceBudget();
        }
    }

    public ReplaySnapshot? TrySnapshot()
    {
        lock (gate)
        {
            if (video.Count == 0 || pinned != null)
                return null;

            long end = video.Last!.Value.End;
            long cutoff = end - historyTicks;
            var first = video.First!;
            for (var node = first.Next; node != null && node.Value.Timestamp <= cutoff; node = node.Next)
                if (node.Value.KeyFrame)
                    first = node;

            var selectedVideo = new List<EncodedSample>();
            var selectedAudio = new List<EncodedSample>();
            for (var node = first; node != null; node = node.Next)
            {
                selectedVideo.Add(node.Value);
            }
            foreach (var sample in audio)
            {
                if (sample.Timestamp < first.Value.Timestamp)
                    continue;
                if (sample.End > end)
                    break;

                selectedAudio.Add(sample);
            }

            var snapshot = new ReplaySnapshot(selectedVideo.AsReadOnly(), selectedAudio.AsReadOnly(), ReleaseSnapshot);
            pinned = new HashSet<EncodedSample>(selectedVideo);
            pinned.UnionWith(selectedAudio);
            return snapshot;
        }
    }

    private void Append(LinkedList<EncodedSample> track, EncodedSample sample)
    {
        if (track.Last is { } last && sample.Timestamp <= last.Value.Timestamp)
            throw new ArgumentException("Each track must arrive in increasing timestamp order.", nameof(sample));

        track.AddLast(sample);
        liveBytes += sample.RetainedBytes;
    }

    private void EnforceBudget()
    {
        while (liveBytes > byteLimit - retiredBytes)
        {
            if (keyFrames.Count == 0)
            {
                Reset();
                return;
            }

            EvictToNextKeyFrame();
        }
    }

    private void EvictToNextKeyFrame()
    {
        long next = keyFrames.Dequeue();
        TrimBefore(video, next);
        TrimBefore(audio, next);
    }

    private void TrimBefore(LinkedList<EncodedSample> track, long timestamp)
    {
        while (track.First is { } first && first.Value.Timestamp < timestamp)
        {
            liveBytes -= first.Value.RetainedBytes;
            if (pinned?.Contains(first.Value) == true)
                retiredBytes += first.Value.RetainedBytes;
            track.RemoveFirst();
        }
    }

    private void ReleaseSnapshot()
    {
        lock (gate)
        {
            pinned = null;
            retiredBytes = 0;
        }
    }
}

public sealed class ReplaySnapshot : IDisposable
{
    private Action? release;

    internal ReplaySnapshot(IReadOnlyList<EncodedSample> video, IReadOnlyList<EncodedSample> audio, Action release)
    {
        Video = video;
        Audio = audio;
        this.release = release;
    }

    public IReadOnlyList<EncodedSample> Video { get; private set; }
    public IReadOnlyList<EncodedSample> Audio { get; private set; }

    public void Dispose()
    {
        Video = Array.Empty<EncodedSample>();
        Audio = Array.Empty<EncodedSample>();
        Interlocked.Exchange(ref release, null)?.Invoke();
    }
}
