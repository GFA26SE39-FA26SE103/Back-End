using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record ActivePlan(Guid RecommendationId, DateOnly WorkDate, string Role, int Target, string Status);

public sealed partial class RecommendationWork
{
    private sealed record AdviceMatch(Recommendation Row, ActivePlan? Plan = null, bool Refresh = false, StaffingImpact[]? Impacts = null,
        bool Redraft = false, FollowUp? FollowUp = null);

    private static int? Peak(HistoricalRecommendationEvidence pattern) =>
        pattern.Assessment?.RepeatHour ?? pattern.LocalHour;

    private static bool SameIssue(HistoricalRecommendationEvidence left, HistoricalRecommendationEvidence right) =>
        left.ZoneId == right.ZoneId && left.EventType == right.EventType && left.Source == right.Source
        && left.DataScope == right.DataScope && left.TimeZone == right.TimeZone && Peak(left) == Peak(right)
        && HistoricalRecommendationReader.ActionFor(left) == HistoricalRecommendationReader.ActionFor(right);

    private async Task<(ActivePlan? Active, DateTime? LastEnd, Guid? LastOwner)> PlanState(
        HistoricalRecommendationEvidence issue, CancellationToken ct)
    {
        if (issue.DataScope != "LIVE" || issue.Source != HistoricalRecommendationReader.Events ||
            Peak(issue) is null || !await store.StaffingReady(ct)) return default;

        var zone = issue.ZoneId;
        var targets = await store.List<StaffingRequirement>(r => r.Status == "APPROVED" && r.ZoneId == zone, ct);
        DateTime? lastEnd = null;
        Guid? owner = null;
        foreach (var target in targets.OrderBy(r => r.WorkDate).ThenBy(r => r.ApprovedAt))
        {
            var row = await store.Find<Recommendation>(target.RecommendationId, ct);
            if (row?.Status != RecommendationStatus.Accepted || ReadHistorical(row) is not { } saved
                || !SameIssue(issue, saved.Evidence)) continue;
            var shift = await store.Find<Shift>(target.ShiftId, ct);
            if (shift is null) continue;
            var slot = calendar.Window(target.WorkDate, shift.StartTime, shift.EndTime);
            if (slot.EndsAt > clock.UtcNow)
            {
                var impact = await Evaluate(target, saved.Evidence, ct);
                var status = impact.Status == "INSUFFICIENT" ? "PENDING" : impact.Status;
                return (new(row.RecommendationId, target.WorkDate, impact.Role, target.RequiredStaff, status), null, null);
            }
            if (target.WorkDate <= issue.To && (lastEnd == null || lastEnd < slot.EndsAt))
                (lastEnd, owner) = (slot.EndsAt, row.RecommendationId);
        }
        return (null, lastEnd, owner);
    }

    private async Task<Dictionary<HistoricalRecommendationEvidence, AdviceMatch>> ReadAiHistory(Guid supermarketId,
        HistoricalRecommendationEvidence[] patterns, Func<HistoricalRecommendationEvidence, StaffingContext?> context,
        Dictionary<HistoricalRecommendationEvidence, HistoricalAnalysisGroup> groups,
        Dictionary<HistoricalRecommendationEvidence, FollowUp> tried, CancellationToken ct)
    {
        var zoneIds = patterns.Select(pattern => pattern.ZoneId).Distinct().ToArray();
        var existing = await store.List<Recommendation>(row => row.SupermarketId == supermarketId
            && row.EventId == null && row.ZoneId.HasValue && zoneIds.Contains(row.ZoneId.Value)
            && (row.RecommendationType == HistoricalRecommendationReader.ReviewCoverage
                || row.RecommendationType == HistoricalRecommendationReader.InspectZone
                || row.RecommendationType == HistoricalRecommendationReader.ReviewIncidentPrevention), ct);
        var history = existing.OrderByDescending(row => row.GeneratedAt).ThenBy(row => row.RecommendationId)
            .Select(row => (Row: row, Data: ReadHistorical(row))).ToArray();
        var reusable = new Dictionary<HistoricalRecommendationEvidence, AdviceMatch>();
        foreach (var pattern in patterns)
        {
            var state = await PlanState(pattern, ct);
            // A published trial takes precedence even over a newer, identical analysis without a target.
            if (state.Active is { } plan && existing.Find(r => r.RecommendationId == plan.RecommendationId) is { } planned)
            {
                reusable[pattern] = new(planned, plan);
                continue;
            }
            if (state.LastEnd is { } end && !groups[pattern].Records.Any(r => r.RecordedAt >= end &&
                TimeZoneInfo.ConvertTimeFromUtc(r.RecordedAt, calendar.TimeZone).Hour == Peak(pattern))
                && existing.Find(r => r.RecommendationId == state.LastOwner) is { } completed)
            {
                reusable[pattern] = new(completed, Impacts: await Impacts(completed, ReadHistorical(completed)!.Value.Evidence, ct));
                continue;
            }

            AdviceMatch? pending = null;
            foreach (var (row, data) in history)
            {
                if (data is not { Model: not null } saved || !SameIssue(pattern, saved.Evidence)
                    || row.GeneratedAt < state.LastEnd) continue;
                var exact = saved.Evidence == pattern && saved.Staffing == context(pattern);
                var current = IsCurrentAdvice(row.SupportingDataJson);
                var relatedIssue = pattern.DataScope == "LIVE" && saved.Evidence.RuleVersion == pattern.RuleVersion
                    && (Peak(pattern) != null || saved.Evidence.From <= pattern.To && pattern.From <= saved.Evidence.To);
                if (row.Status == RecommendationStatus.Accepted && (relatedIssue || exact && current))
                {
                    var impacts = await Impacts(row, saved.Evidence, ct);
                    var follow = impacts.Length > 0 ? null : await Follow(row, saved.Evidence, ct);
                    // An action in progress is not suggested twice. After its review day, a problem that is still there,
                    // or that came back after improving, needs a new decision.
                    if (follow is { Status: "STILL_HAPPENING" or "INSUFFICIENT" }
                        || follow is { Status: "IMPROVED" } && pattern.From >= follow.ReviewOn)
                    {
                        if (follow.Status == "STILL_HAPPENING") tried[pattern] = follow;
                        break;
                    }
                    reusable[pattern] = new(row, Impacts: impacts, FollowUp: follow);
                    break;
                }
                if (!current || row.Status == RecommendationStatus.Dismissed) continue;
                var redraft = saved.Model == RulesModel;
                if (exact) pending ??= new(row, Redraft: redraft);
                else if (relatedIssue && row.Status is RecommendationStatus.Available or RecommendationStatus.Deferred)
                    pending ??= new(row, Refresh: true, Redraft: redraft);
            }
            if (pending != null) reusable.TryAdd(pattern, pending);
        }
        return reusable;
    }
}
