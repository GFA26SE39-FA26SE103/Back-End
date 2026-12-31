namespace Supermarket.Application;

public sealed record TrafficSample(Guid ZoneId, string ZoneName, DateTime BucketUtc, int ObservedSeconds,
    long PeopleSeconds, long? QueueSeconds, Guid CameraId, string ConfigurationKey,
    string SourceType = TrafficSource.Live, int? MaxWaitSeconds = null);
public sealed record TrafficContext(int Samples, double MeanPeople, double? MeanQueue,
    string? AdjacentZone, double? AdjacentQueue, int MatchedSamples, double? MatchedSourceQueue);

public static class TrafficComparison
{
    // Each event start contributes once. Exclude gaps, ambiguous camera coverage and partial buckets.
    public static TrafficContext? Compare(Guid zone, IEnumerable<DateTime> starts, IReadOnlyList<TrafficSample> rows)
    {
        var times = starts.Select(t => t.Ticks / TimeSpan.TicksPerMinute / 5).Distinct().ToHashSet();
        var samples = rows.Where(r => r.ObservedSeconds >= 240 && times.Contains(r.BucketUtc.Ticks / TimeSpan.TicksPerMinute / 5))
            .GroupBy(r => (r.ZoneId, r.BucketUtc)).Where(g => g.Count() == 1).Select(g => g.Single())
            .GroupBy(r => r.ZoneId).Where(g => g.Select(r => (r.CameraId, r.ConfigurationKey)).Distinct().Count() == 1)
            .SelectMany(g => g).ToArray();
        var source = samples.Where(r => r.ZoneId == zone).ToDictionary(r => r.BucketUtc);
        if (source.Count == 0) return null;
        var paired = samples.Where(r => r.ZoneId != zone && r.QueueSeconds.HasValue
                && source.GetValueOrDefault(r.BucketUtc)?.QueueSeconds != null)
            .GroupBy(r => r.ZoneId)
            .Where(g => g.Count() >= 2 && g.Count() * 5 >= times.Count * 4 && g.Select(r => r.BucketUtc.Date).Distinct().Count() >= 2)
            .Select(g => new { Id = g.Key, Name = g.First().ZoneName, Count = g.Count(),
                Other = Queue(g), Here = Queue(g.Select(r => source[r.BucketUtc])) })
            .Where(p => p.Other < p.Here).OrderByDescending(p => p.Count).ThenBy(p => p.Other).ThenBy(p => p.Id).FirstOrDefault();
        return new(source.Count, Math.Round(source.Values.Average(r => (double)r.PeopleSeconds / r.ObservedSeconds), 1),
            source.Values.All(r => r.QueueSeconds.HasValue) ? Queue(source.Values) : null,
            paired?.Name, paired?.Other, paired?.Count ?? 0, paired?.Here);

        static double Queue(IEnumerable<TrafficSample> set) =>
            Math.Round(set.Average(r => (double)r.QueueSeconds!.Value / r.ObservedSeconds), 1);
    }
}
