using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record ActivityCell(Guid ZoneId, int Weekday, int Hour, int Events, int Incidents);
public sealed record ActivityZone(Guid ZoneId, string Name, Guid FloorId, string Floor, string Polygon);
public sealed record ActivityHeatmap(ActivityZone[] Zones, ActivityCell[] Cells, AnalyticsWindow Period);
public sealed record HeatmapSelection(Guid ZoneId, DateOnly? From, DateOnly? To, int? Weekday, int? Hour, string Source = "BOTH");
public sealed record HeatmapRecord(Guid Id, string TypeName, bool IsEvent, DateTime RecordedAt);
public sealed record HeatmapRecords(Dictionary<string, int> Counts, HeatmapRecord[] Records);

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
        return new(zones, counts.Select(x => new ActivityCell(x.Key.Zone, x.Key.Weekday, x.Key.Hour, x.Value.Events, x.Value.Incidents)).ToArray(), window);
    }

    public async Task<HeatmapRecords> Records(HeatmapSelection query, CancellationToken ct)
    {
        var window = await Window(new(query.From, query.To, query.ZoneId), ct);
        if (query.ZoneId == Guid.Empty || query.Hour is < 0 or > 23 || query.Weekday is < 0 or > 6
            || query.Source is not ("EVENTS" or "INCIDENTS" or "BOTH"))
            throw new ApplicationException("INVALID_HEATMAP_FILTER", "Choose a valid heatmap cell.", 400);

        var counts = new Dictionary<string, int>();
        var latest = new PriorityQueue<HeatmapRecord, DateTime>();
        await foreach (var row in queries.Activity(window, details: true).WithCancellation(ct))
        {
            if (query.Source != "BOTH" && row.IsEvent != (query.Source == "EVENTS")) continue;
            var utc = DateTime.SpecifyKind(row.RecordedAt, DateTimeKind.Utc);
            var local = TimeZoneInfo.ConvertTimeFromUtc(utc, calendar.TimeZone);
            if (query.Hour.HasValue && local.Hour != query.Hour ||
                query.Weekday.HasValue && ((int)local.DayOfWeek + 6) % 7 != query.Weekday) continue;
            counts[row.TypeName] = counts.GetValueOrDefault(row.TypeName) + 1;
            latest.Enqueue(new(row.RecordId, row.TypeName, row.IsEvent, utc), utc);
            if (latest.Count > 100) latest.Dequeue();
        }
        return new(counts, latest.UnorderedItems.Select(x => x.Element).OrderByDescending(x => x.RecordedAt).ToArray());
    }
}
