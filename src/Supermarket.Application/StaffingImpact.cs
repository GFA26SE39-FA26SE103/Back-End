using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record StaffingImpact(DateOnly WorkDate, string Role, int Target, string Status,
    DateOnly? Baseline = null, int? Hour = null, int? BeforeStaff = null, int? AfterStaff = null,
    double? Before = null, double? After = null, string? Reason = null);

public static class ImpactComparison
{
    // Operational thresholds, not a test of statistical significance.
    public static StaffingImpact Compare(StaffingImpact impact, DateTime before, DateTime after,
        IReadOnlyList<TrafficSample> earlier, IReadOnlyList<TrafficSample> later, bool checkout)
    {
        StaffingImpact Missing(string reason) => impact with { Status = "INSUFFICIENT", Reason = reason };
        var all = earlier.Concat(later).ToArray();
        if (all.Select(x => (x.ZoneId, x.CameraId, x.ConfigurationKey)).Distinct().Count() > 1)
            return Missing("Camera or configuration changed");
        bool Complete(IReadOnlyList<TrafficSample> samples, DateTime start) =>
            samples.Count == 12 && samples.OrderBy(x => x.BucketUtc).Select((x, i) =>
                x.BucketUtc == start.AddMinutes(5 * i) && x.ObservedSeconds is >= 240 and <= 300
                && (!checkout || x.QueueSeconds.HasValue)).All(valid => valid);
        if (!Complete(earlier, before) || !Complete(later, after)) return Missing("Incomplete camera data");

        static double Mean(IReadOnlyList<TrafficSample> rows, bool queue) =>
            rows.Sum(x => queue ? x.QueueSeconds!.Value : x.PeopleSeconds) / (double)rows.Sum(x => x.ObservedSeconds);
        // Occupancy is a proxy for load only when queue length is the outcome.
        var load = Mean(earlier, false);
        if (checkout && (load <= 0 || Math.Abs(Mean(later, false) - load) > load * 0.2))
            return Missing("Different crowd levels");
        var a = Mean(earlier, checkout);
        var b = Mean(later, checkout);
        if (a <= 0) return Missing("No baseline activity");
        return impact with { Before = Math.Round(a, 2), After = Math.Round(b, 2),
            Status = b <= a * 0.8 ? "IMPROVED" : b >= a * 1.2 ? "WORSENED" : "STABLE" };
    }
}

public sealed partial class RecommendationWork
{
    private async Task<StaffingImpact?> PriorImpact(HistoricalRecommendationEvidence pattern, CancellationToken ct)
    {
        var hour = pattern.Assessment?.RepeatHour ?? pattern.LocalHour;
        if (hour == null || !await store.StaffingReady(ct)) return null;
        var zone = pattern.ZoneId;
        var last = pattern.To;
        var first = last.AddDays(-90);
        var targets = await store.List<StaffingRequirement>(r => r.ZoneId == zone && r.Status == "APPROVED"
            && r.WorkDate <= last && r.WorkDate >= first, ct);
        foreach (var target in targets.OrderByDescending(r => r.WorkDate).ThenByDescending(r => r.ApprovedAt))
        {
            var source = await store.Find<Recommendation>(target.RecommendationId, ct);
            if (source?.Status != RecommendationStatus.Accepted || ReadHistorical(source) is not { } saved
                || saved.Evidence.DataScope != "LIVE" || saved.Evidence.ZoneId != zone
                || saved.Evidence.EventType != pattern.EventType
                || (saved.Evidence.Assessment?.RepeatHour ?? saved.Evidence.LocalHour) != hour) continue;
            var outcome = await Evaluate(target, saved.Evidence, ct);
            if (outcome.After.HasValue) return outcome;
        }
        return null;
    }

    private async Task<StaffingImpact[]> Impacts(Recommendation row, HistoricalRecommendationEvidence history, CancellationToken ct)
    {
        if (history.DataScope != "LIVE" || history.Source != HistoricalRecommendationReader.Events || !await store.StaffingReady(ct))
            return [];
        var targets = await store.List<StaffingRequirement>(r => r.RecommendationId == row.RecommendationId && r.Status == "APPROVED", ct);
        var results = new List<StaffingImpact>();
        foreach (var target in targets.OrderByDescending(r => r.WorkDate))
            results.Add(await Evaluate(target, history, ct));
        return results.ToArray();
    }

    private async Task<StaffingImpact> Evaluate(StaffingRequirement target, HistoricalRecommendationEvidence history, CancellationToken ct)
    {
        var day = target.WorkDate;
        var specialty = await store.Find<StaffSpecialty>(target.SpecialtyId, ct);
        var result = new StaffingImpact(day, specialty?.Name ?? "Staff", target.RequiredStaff, "INSUFFICIENT");
        var shift = await store.Find<Shift>(target.ShiftId, ct);
        var hour = history.Assessment?.RepeatHour ?? history.LocalHour;
        if (shift is null) return result with { Reason = "Shift unavailable" };
        var window = calendar.Window(day, shift.StartTime, shift.EndTime);
        var now = clock.UtcNow;
        if (now >= window.StartsAt && now < window.EndsAt) return result with { Status = "MONITORING", Hour = hour };
        if (hour is null || target.ZoneId != history.ZoneId)
            return now < window.StartsAt ? result with { Status = "PENDING" } : result with { Reason = "No matching zone or hour" };
        var start = calendar.DayStart(day).AddHours(hour.Value);
        if (start < window.StartsAt || start.AddHours(1) > window.EndsAt)
            return now < window.StartsAt ? result with { Status = "PENDING" } : result with { Reason = "Peak hour outside shift" };
        var baseline = history.To.AddDays(-((7 + (int)history.To.DayOfWeek - (int)day.DayOfWeek) % 7));
        result = result with { Hour = hour, Baseline = baseline >= history.From ? baseline : null };
        var previous = calendar.DayStart(baseline).AddHours(hour.Value);
        var roster = await store.List<ShiftAssignment>(a => a.Status == ShiftAssignmentStatus.Scheduled
            && ((a.WorkDate == day && a.ShiftId == target.ShiftId) || a.WorkDate == baseline), ct);
        var ids = roster.Select(a => a.ShiftAssignmentId).ToArray();
        var links = (await store.List<StaffZoneAssignment>(a => a.ZoneId == target.ZoneId && ids.Contains(a.ShiftAssignmentId), ct))
            .ToLookup(a => a.ShiftAssignmentId);
        var users = roster.Select(a => a.UserId).Distinct().ToArray();
        var staff = (await store.List<UserAccount>(u => users.Contains(u.UserId), ct)).ToDictionary(u => u.UserId);
        var shifts = roster.Select(a => a.ShiftId).Distinct().ToArray();
        var templates = (await store.List<Shift>(s => shifts.Contains(s.ShiftId), ct)).ToDictionary(s => s.ShiftId);
        ShiftAssignment[] At(DateOnly date, DateTime time) => roster.Where(a =>
        {
            if (a.WorkDate != date || !templates.TryGetValue(a.ShiftId, out var template)) return false;
            var slot = calendar.Window(date, template.StartTime, template.EndTime);
            return slot.StartsAt <= time && slot.EndsAt >= time.AddHours(1)
                && links[a.ShiftAssignmentId].Any(z => z.AssignedAt <= time &&
                    (z.UnassignedAt >= time.AddHours(1) || z.UnassignedAt == null && z.Status == "ACTIVE"));
        }).ToArray();
        int Count(ShiftAssignment[] rows, Guid role) => rows.Where(a => staff.GetValueOrDefault(a.UserId)?.SpecialtyId == role)
            .Select(a => a.UserId).Distinct().Count();
        var current = At(day, start);
        if (Count(current, target.SpecialtyId) < target.RequiredStaff)
            return now < window.StartsAt ? result with { Status = "PENDING" } : result with { Reason = "Target not covered" };
        if (now < window.StartsAt) return result with { Status = "SCHEDULED" };
        if (baseline < history.From || previous.AddHours(1) > target.ApprovedAt)
            return result with { Reason = "No matching weekday before approval" };
        var prior = At(baseline, previous);
        static bool Verified(ShiftAssignment[] rows, DateTime time) => rows.Length > 0
            && rows.All(a => a.CheckInAt <= time && a.CheckOutAt >= time.AddHours(1));
        // A counter with nobody rostered before is the gap a Cashier target closes, not missing attendance data.
        var uncovered = prior.Length == 0 && specialty?.Code is ("SPC-01" or "CASHIER") && roster.Any(a => a.WorkDate == baseline);
        if (!uncovered && !Verified(prior, previous) || !Verified(current, start)
            || prior.Concat(current).Any(a => staff.GetValueOrDefault(a.UserId)?.SpecialtyId is null))
            return result with { Reason = "Attendance not verified" };
        var before = Count(prior, target.SpecialtyId);
        var after = Count(current, target.SpecialtyId);
        result = result with { BeforeStaff = before, AfterStaff = after };
        if (before >= after) return result with { Reason = "No staffing increase" };
        var checkout = HistoricalRecommendationReader.ActionFor(history) == HistoricalRecommendationReader.ReviewCoverage;
        if (checkout)
        {
            var cashier = (await store.List<StaffSpecialty>(ct: ct)).FirstOrDefault(s => s.Code is "SPC-01" or "CASHIER");
            if (cashier == null || Count(current, cashier.SpecialtyId) == 0 ||
                (target.SpecialtyId != cashier.SpecialtyId && Count(current, cashier.SpecialtyId) != Count(prior, cashier.SpecialtyId)))
                return result with { Reason = "Cashier coverage not comparable" };
        }
        async Task<TrafficSample[]> Samples(DateOnly date, DateTime time) =>
            (await historical.Traffic(target.ZoneId, new AnalyticsWindow(date, date, calendar.TimeZone.Id,
                time, time.AddHours(1), now, target.ZoneId, [calendar.DayStart(date)]), ct))
            .Where(x => x.ZoneId == target.ZoneId).ToArray();
        return ImpactComparison.Compare(result, previous, start, await Samples(baseline, previous), await Samples(day, start), checkout);
    }
}
