using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record ActivityCell(Guid ZoneId, int Weekday, int Hour, int Events, int Incidents);
public sealed record ActivityZone(Guid ZoneId, string Name, Guid FloorId, string Floor, string Polygon);
public sealed record ActivityHeatmap(ActivityZone[] Zones, ActivityCell[] Cells);

public sealed partial class ManagerAnalytics
{
    public async Task<ActivityHeatmap> Heatmap(AnalyticsQuery query, CancellationToken ct)
    {
        var window = await Window(query, ct);
        var floors = (await store.List<Floor>(ct: ct)).ToDictionary(f => f.FloorId);
        var zones = (await store.List<Zone>(ct: ct)).Where(z => query.ZoneId == null || z.ZoneId == query.ZoneId)
            .OrderBy(z => floors.GetValueOrDefault(z.FloorId)?.FloorNumber).ThenBy(z => z.Name)
            .Select(z => new ActivityZone(z.ZoneId, z.Name, z.FloorId, floors.GetValueOrDefault(z.FloorId)?.Name ?? "Unknown floor", z.MapPolygon)).ToArray();
        var counts = new Dictionary<(Guid Zone, int Weekday, int Hour), (int Events, int Incidents)>();
        await foreach (var row in queries.Activity(window).WithCancellation(ct))
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(row.RecordedAt, DateTimeKind.Utc), calendar.TimeZone);
            var key = (row.ZoneId, ((int)local.DayOfWeek + 6) % 7, local.Hour);
            var tally = counts.GetValueOrDefault(key);
            if (row.IsEvent) tally.Events++; else tally.Incidents++;
            counts[key] = tally;
        }
        return new(zones, counts.Select(x => new ActivityCell(x.Key.Zone, x.Key.Weekday, x.Key.Hour, x.Value.Events, x.Value.Incidents)).ToArray());
    }
}
