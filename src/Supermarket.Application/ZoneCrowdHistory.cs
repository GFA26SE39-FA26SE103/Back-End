namespace Supermarket.Application;

/// <summary>
/// Recent people counts per Zone, kept in memory for the live crowd heatmap only. One sample per source second, so a fast
/// camera does not weigh more than a slow one. History for reports stays in TrafficMetricBucket.
/// </summary>
public sealed class ZoneCrowdHistory(IClock clock)
{
    private sealed class Track(DateTime version)
    {
        public readonly DateTime Version = version;
        public readonly Queue<(long Second, long People)> Samples = new();
        public long Last = -1;
    }

    private readonly Dictionary<Guid, Track> zones = [];
    private readonly Lock gate = new();

    /// <summary>A changed Zone configuration starts over: counts of the previous area are not comparable.</summary>
    public void Record(Guid zoneId, DateTime configVersion, DateTime capturedAt, long people)
    {
        if (people < 0) return;
        var second = Second(capturedAt);
        lock (gate)
        {
            if (!zones.TryGetValue(zoneId, out var track) || track.Version != configVersion) zones[zoneId] = track = new(configVersion);
            if (second <= track.Last) return;
            track.Last = second;
            track.Samples.Enqueue((second, people));
            var oldest = second - CrowdHeatmapPolicy.MaxWindowSeconds;
            while (track.Samples.Peek().Second <= oldest) track.Samples.Dequeue();
        }
    }

    /// <summary>Average of the measured seconds inside the window; null when nothing was measured in it.</summary>
    public double? Average(Guid zoneId, int windowSeconds)
    {
        var oldest = Second(clock.UtcNow) - windowSeconds;
        lock (gate)
        {
            if (!zones.TryGetValue(zoneId, out var track)) return null;
            long people = 0, measured = 0;
            foreach (var sample in track.Samples)
                if (sample.Second > oldest) { people += sample.People; measured++; }
            return measured == 0 ? null : (double)people / measured;
        }
    }

    public void Clear() { lock (gate) zones.Clear(); }
    private static long Second(DateTime value) => value.Ticks / TimeSpan.TicksPerSecond;
}
