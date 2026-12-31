using Supermarket.Domain;

namespace Supermarket.Application;

public static class TrafficSource
{
    public const string Live = "LIVE";
    public const string Recorded = "RECORDED";
}

/// <summary>Measured seconds of one Zone in one hour after <see cref="AnalyticsWindow.FromUtc"/>; overlapping cameras are already reduced to one.</summary>
public sealed record TrafficTotals(Guid ZoneId, int HourOffset, long ObservedSeconds, long PeopleSeconds,
    long QueueObservedSeconds, long QueueSeconds, int? MaxWaitSeconds = null);
/// <summary>Finished waits of one Zone in one hour. Each counter interval already uses a single camera.</summary>
public sealed record WaitTotals(Guid ZoneId, int HourOffset, long FinishedWaits, long TotalWaitSeconds, long Served, long LeftQueue, long LostByCamera);
/// <summary>Null when nothing was measured; zero always means a measured zero. Density (people per m²) is set for one Zone with an area only.</summary>
public sealed record TrafficFigures(long ObservedSeconds, double? AveragePeople, double? AverageQueue,
    int? LongestWaitSeconds = null, double? Density = null,
    // Average wait = total finished wait time / finished waits. People lost by the camera are neither served nor left.
    int? AverageWaitSeconds = null, long? FinishedWaits = null, long? LeftQueue = null, long? LostByCamera = null);
public sealed record TrafficHour(int Hour, TrafficFigures Figures);
public sealed record TrafficZone(Guid ZoneId, string ZoneName, TrafficFigures Figures, int? BusiestHour, TrafficHour[] Hours);
public sealed record CustomerTraffic(AnalyticsWindow Period, string Source, TrafficFigures Summary, int? BusiestHour,
    TrafficHour[] Hours, TrafficZone[] Zones);

public sealed partial class ManagerAnalytics
{
    /// <summary>Average people present per monitored Zone, never a visitor count. One source per call: LIVE and RECORDED are never combined.</summary>
    public async Task<CustomerTraffic> Traffic(AnalyticsQuery query, string source, CancellationToken ct)
    {
        UseCase.Manager(user);
        if (source is not (TrafficSource.Live or TrafficSource.Recorded))
            throw new ApplicationException("INVALID_ANALYTICS_QUERY", "Use LIVE or RECORDED as the source.", 400);
        var window = await Window(query, ct);
        return await Traffic(window, source, await AnalyticsZoneList(window, ct), ct);
    }

    private Task<List<Zone>> AnalyticsZoneList(AnalyticsWindow window, CancellationToken ct)
        => store.List<Zone>(z => window.ZoneId == null || z.ZoneId == window.ZoneId, ct);

    private async Task<CustomerTraffic> Traffic(AnalyticsWindow window, string source, List<Zone> zones, CancellationToken ct)
    {
        int Hour(int offset) => TimeZoneInfo.ConvertTimeFromUtc(window.FromUtc.AddHours(offset), calendar.TimeZone).Hour;
        var rows = (await queries.Traffic(window, source, ct)).Select(row => (Row: row, Hour: Hour(row.HourOffset))).ToArray();
        var waits = (await queries.Waits(window, source, ct)).Select(row => (Row: row, Hour: Hour(row.HourOffset))).ToArray();
        var (summary, busiest, hours) = Figures(rows, waits);
        var byZone = rows.ToLookup(item => item.Row.ZoneId);
        var waitsByZone = waits.ToLookup(item => item.Row.ZoneId);
        return new(window, source, summary, busiest, hours, zones.OrderBy(zone => zone.Name).ThenBy(zone => zone.ZoneId).Select(zone =>
        {
            var (total, peak, zoneHours) = Figures(byZone[zone.ZoneId], waitsByZone[zone.ZoneId], zone.AreaM2);
            return new TrafficZone(zone.ZoneId, zone.Name, total, peak, zoneHours);
        }).ToArray());
    }

    private static (TrafficFigures Total, int? Busiest, TrafficHour[] Hours) Figures(IEnumerable<(TrafficTotals Row, int Hour)> source,
        IEnumerable<(WaitTotals Row, int Hour)> finished, decimal? areaM2 = null)
    {
        var rows = source.ToLookup(item => item.Hour, item => item.Row);
        var waits = finished.ToLookup(item => item.Hour, item => item.Row);
        var hours = Enumerable.Range(0, 24).Select(hour => new TrafficHour(hour, Average(rows[hour], waits[hour]))).ToArray();
        var busiest = hours.Where(hour => hour.Figures.AveragePeople > 0).OrderByDescending(hour => hour.Figures.AveragePeople).FirstOrDefault();
        return (Average(rows.SelectMany(group => group), waits.SelectMany(group => group)), busiest?.Hour, hours);

        TrafficFigures Average(IEnumerable<TrafficTotals> values, IEnumerable<WaitTotals> outcomes)
        {
            long observed = 0, people = 0, queueObserved = 0, queue = 0;
            int? wait = null;
            foreach (var value in values)
            {
                observed += value.ObservedSeconds; people += value.PeopleSeconds;
                queueObserved += value.QueueObservedSeconds; queue += value.QueueSeconds;
                if (value.MaxWaitSeconds is { } longest) wait = Math.Max(wait ?? 0, longest);
            }
            long? count = null, left = null, lost = null;
            long waited = 0;
            foreach (var value in outcomes)
            {
                count = (count ?? 0) + value.FinishedWaits; waited += value.TotalWaitSeconds;
                left = (left ?? 0) + value.LeftQueue; lost = (lost ?? 0) + value.LostByCamera;
            }
            return new(observed, Mean(people, observed), Mean(queue, queueObserved), wait,
                observed > 0 && areaM2 > 0 ? Math.Round((double)people / observed / (double)areaM2, 2) : null,
                count > 0 ? (int)Math.Round((double)waited / count.Value) : null, count, left, lost);
        }
        static double? Mean(long total, long seconds) => seconds == 0 ? null : Math.Round((double)total / seconds, 1);
    }
}
