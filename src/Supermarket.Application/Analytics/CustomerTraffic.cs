using Supermarket.Domain;

namespace Supermarket.Application;

public static class TrafficSource
{
    public const string Live = "LIVE";
    public const string Recorded = "RECORDED";
}

/// <summary>Measured seconds of one Zone in one hour after <see cref="AnalyticsWindow.FromUtc"/>; overlapping cameras are already reduced to one.</summary>
public sealed record TrafficTotals(Guid ZoneId, int HourOffset, long ObservedSeconds, long PeopleSeconds,
    long QueueObservedSeconds, long QueueSeconds);
/// <summary>Averages are null when nothing was measured; zero always means a measured zero.</summary>
public sealed record TrafficFigures(long ObservedSeconds, double? AveragePeople, double? AverageQueue);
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
        var rows = (await queries.Traffic(window, source, ct)).Select(row => (Row: row,
            Hour: TimeZoneInfo.ConvertTimeFromUtc(window.FromUtc.AddHours(row.HourOffset), calendar.TimeZone).Hour)).ToArray();
        var (summary, busiest, hours) = Figures(rows);
        var byZone = rows.ToLookup(item => item.Row.ZoneId);
        return new(window, source, summary, busiest, hours, zones.OrderBy(zone => zone.Name).ThenBy(zone => zone.ZoneId).Select(zone =>
        {
            var (total, peak, zoneHours) = Figures(byZone[zone.ZoneId]);
            return new TrafficZone(zone.ZoneId, zone.Name, total, peak, zoneHours);
        }).ToArray());
    }

    private static (TrafficFigures Total, int? Busiest, TrafficHour[] Hours) Figures(IEnumerable<(TrafficTotals Row, int Hour)> source)
    {
        var rows = source.ToLookup(item => item.Hour, item => item.Row);
        var hours = Enumerable.Range(0, 24).Select(hour => new TrafficHour(hour, Average(rows[hour]))).ToArray();
        var busiest = hours.Where(hour => hour.Figures.AveragePeople > 0).OrderByDescending(hour => hour.Figures.AveragePeople).FirstOrDefault();
        return (Average(rows.SelectMany(group => group)), busiest?.Hour, hours);

        static TrafficFigures Average(IEnumerable<TrafficTotals> values)
        {
            long observed = 0, people = 0, queueObserved = 0, queue = 0;
            foreach (var value in values)
            {
                observed += value.ObservedSeconds; people += value.PeopleSeconds;
                queueObserved += value.QueueObservedSeconds; queue += value.QueueSeconds;
            }
            return new(observed, Mean(people, observed), Mean(queue, queueObserved));
        }
        static double? Mean(long total, long seconds) => seconds == 0 ? null : Math.Round((double)total / seconds, 1);
    }
}
