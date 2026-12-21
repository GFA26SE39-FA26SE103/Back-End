namespace Supermarket.Application;

public sealed record OperationalAssessment(string Trigger, string Priority, int CriticalCount,
    double? LongestMinutes, int? RepeatHour, int RepeatDays, int? RecentWeek, int? PreviousWeek, bool CanPlanStaffing);

internal static class OperationalRules
{
    // Review thresholds, not camera alert thresholds. Compare like-sized windows within the selected period.
    private const int ProlongedMinutes = 15;
    private const int MinimumSeconds = 60;

    internal static OperationalAssessment Assess(List<HistoricalRecordSample> rows, bool events,
        AnalyticsWindow window, Func<DateTime, DateTime> local)
    {
        var critical = rows.Count(r => events ? r.Priority == "CRITICAL" :
            IncidentSlaPolicyService.ReadSnapshot(r.IncidentSla)?.PriorityCode == "CRITICAL");
        var longest = rows.Where(r => r.ClearedAt >= r.RecordedAt).Select(r => (r.ClearedAt - r.RecordedAt)?.TotalMinutes).Max();
        // Keep short episodes in evidence, but don't use them to infer staffing demand.
        var times = rows.Where(r => !events || r.ClearedAt is null ||
                (r.ClearedAt.Value - r.RecordedAt).TotalSeconds >= MinimumSeconds)
            .Select(r => local(r.RecordedAt)).Order().ToArray();
        var burst = times.Zip(times.Skip(1)).Any(p => (p.Second - p.First).TotalHours <= 1);
        var frequent = times.Zip(times.Skip(1)).Any(p => (p.Second.Date - p.First.Date).Days < 7);
        var repeat = times.GroupBy(t => t.Hour)
            .Select(g => new { Hour = g.Key, Days = g.Select(t => t.Date).Distinct().Order().ToArray() })
            .Where(g => g.Days.Zip(g.Days.Skip(1)).Any(p => (p.Second - p.First).Days <= 7))
            .OrderByDescending(g => g.Days.Length).ThenBy(g => g.Hour).FirstOrDefault();
        int? recent = null, previous = null;
        if (window.To.DayNumber - window.From.DayNumber >= 13)
        {
            var start = window.To.AddDays(-6).ToDateTime(TimeOnly.MinValue);
            recent = times.Count(t => t >= start);
            previous = times.Count(t => t >= start.AddDays(-7) && t < start);
        }
        var surge = previous > 0 && recent >= 3 && recent >= previous * 2;
        var trigger = critical > 0 ? "CRITICAL" : longest >= ProlongedMinutes ? "PROLONGED" :
            surge ? "SURGE" : repeat != null ? "REPEATED_HOUR" : burst ? "CLUSTER" : frequent ? "FREQUENT" : "MONITOR";
        var priority = critical > 0 || longest >= ProlongedMinutes || surge || repeat?.Days.Length >= 3
            ? "HIGH" : trigger == "MONITOR" ? "LOW" : "MEDIUM";
        return new(trigger, priority, critical, longest is null ? null : Math.Floor(longest.Value * 10) / 10,
            repeat?.Hour, repeat?.Days.Length ?? 0, recent, previous, events && repeat != null);
    }
}
