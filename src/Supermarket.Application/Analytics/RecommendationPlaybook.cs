using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>How often no one was at the counter when a checkout Event opened. Known excludes Events without that reading.</summary>
public sealed record CounterCoverage(int Unattended, int Known);
/// <summary>The most common Incident title, when it covers at least half of the records. Stays inside the system.</summary>
public sealed record MainIssue(string Title, int Count);
public sealed record RecommendationContext(string Action, MainIssue? MainIssue = null, CounterCoverage? Counter = null, FollowUp? Previous = null);
public sealed record ActionPlan(string Action, DateOnly ReviewOn);
public sealed record FollowUp(string Action, DateOnly ReviewOn, string Status, int Days, int? Before = null, int? After = null);

/// <summary>Chooses the next step from recorded facts. AI only words it, so a suggestion still exists when AI is unavailable.</summary>
public static class RecommendationPlaybook
{
    public const string AddCashier = "ADD_CASHIER";
    public const string AddFloorStaff = "ADD_FLOOR_STAFF";
    public const string RedirectQueue = "REDIRECT_QUEUE";
    public const string CheckCounter = "CHECK_COUNTER";
    public const string ChangeLayout = "CHANGE_LAYOUT";
    public const string ArrangeMaintenance = "ARRANGE_MAINTENANCE";
    public const string CheckMoreOften = "CHECK_MORE_OFTEN";
    public const string Other = "OTHER";
    public const int DefaultReviewDays = 14;
    /// <summary>Smallest average gap, in people, that makes a neighbouring queue worth using.</summary>
    private const double ShorterQueue = 2;

    public static bool IsStaffing(string action) => action is AddCashier or AddFloorStaff;

    public static string[] Options(HistoricalRecommendationEvidence pattern)
    {
        var plan = pattern.DataScope == "LIVE" && CanPlan(pattern);
        return HistoricalRecommendationReader.ActionFor(pattern) switch
        {
            HistoricalRecommendationReader.ReviewCoverage => plan
                ? [AddCashier, AddFloorStaff, RedirectQueue, CheckCounter, Other] : [RedirectQueue, CheckCounter, Other],
            HistoricalRecommendationReader.InspectZone => plan
                ? [ChangeLayout, AddFloorStaff, CheckMoreOften, Other] : [ChangeLayout, CheckMoreOften, Other],
            _ => [ArrangeMaintenance, CheckMoreOften, ChangeLayout, Other]
        };
    }

    public static string Suggest(HistoricalRecommendationEvidence pattern, StaffingContext? staffing, CounterCoverage? counter)
    {
        var plan = pattern.DataScope == "LIVE" && CanPlan(pattern);
        var worked = plan && staffing?.PriorImpact is { Status: "IMPROVED", Role: "Floor Staff" };
        switch (HistoricalRecommendationReader.ActionFor(pattern))
        {
            case HistoricalRecommendationReader.InspectZone:
                return worked ? AddFloorStaff : ChangeLayout;
            case HistoricalRecommendationReader.ReviewIncidentPrevention:
                return pattern.EventType.StartsWith("EQUIPMENT", StringComparison.Ordinal) ? ArrangeMaintenance
                    : pattern.EventType.Contains("OBSTRUCTION", StringComparison.Ordinal) ? ChangeLayout : CheckMoreOften;
        }
        if (counter is not { Known: > 0 }) return worked ? AddFloorStaff : CheckCounter;
        if (MostlyUnattended(counter))
            // Someone was rostered, so another Cashier would not explain or fix the empty counter.
            return plan && !Rostered(staffing) ? AddCashier : CheckCounter;
        if (worked) return AddFloorStaff;
        if (staffing?.Traffic is { AdjacentZone: not null, MatchedSamples: > 0 } traffic
            && traffic.MatchedSourceQueue - traffic.AdjacentQueue >= ShorterQueue) return RedirectQueue;
        return plan ? AddFloorStaff : CheckCounter;
    }

    /// <summary>Standard wording, used when AI is unavailable or leaves a candidate out.</summary>
    public static (string Title, string Description) Write(HistoricalRecommendationEvidence pattern, StaffingContext? staffing, RecommendationContext context)
    {
        var hour = pattern.Assessment?.RepeatHour ?? pattern.LocalHour;
        var time = hour is { } h ? $"{h:00}:00–{(h + 1) % 24:00}:00" : null;
        var at = time is null ? "" : $" at {time}";
        var before = hour is { } start ? $"before {start:00}:00" : "at the start of each shift";
        var zone = pattern.ZoneName;
        var counter = context.Counter;
        var empty = counter is null ? "" : $"No one was at the counter in {counter.Unattended} of {counter.Known} events";
        var issue = context.MainIssue is { } main ? $"“{main.Title}” was reported {Times(main.Count)}."
            : $"{pattern.EventTypeName} was reported {Times(pattern.EventCount)}.";
        var incident = pattern.Source == HistoricalRecommendationReader.Incidents;
        var (title, text) = context.Action switch
        {
            AddCashier => ($"Cover {zone}{at}", $"{empty}. Schedule a Cashier for {time}."),
            AddFloorStaff when staffing?.PriorImpact is { Status: "IMPROVED", Before: { } was, After: { } now, WorkDate: var day } =>
                ($"Repeat Floor Staff support{at}", $"On {day:d MMM} the average went from {was:0.#} to {now:0.#} people with Floor Staff. Schedule them again for {time}."),
            AddFloorStaff => ($"Add queue support at {zone}{at}", $"The counter was attended but the queue still built up. Schedule Floor Staff to guide customers for {time}."),
            RedirectQueue when staffing?.Traffic is { AdjacentZone: { } other } traffic =>
                ($"Guide customers to {other}{at}", $"{zone} averaged {traffic.MatchedSourceQueue:0.#} waiting while {other} had {traffic.AdjacentQueue:0.#}. Check {other} is open, then guide customers there."),
            CheckCounter when MostlyUnattended(counter) =>
                ($"Keep {zone} attended{at}", Rostered(staffing) ? $"{empty}, although staff were scheduled. Check breaks and cover for this counter."
                    : $"{empty}. Check who should cover this counter."),
            CheckCounter when counter is { Known: > 0 } => ($"Check {zone}{at}", "The counter was attended but the queue still built up. Check what slows down service."),
            CheckCounter => ($"Check {zone}{at}", "It is not known whether the counter was attended. Check it on site before changing the schedule."),
            ArrangeMaintenance => ($"Inspect equipment in {zone}", $"{issue} Arrange a full inspection instead of another quick fix."),
            ChangeLayout when incident => ($"Keep {zone} clear", $"{issue} Give these items a fixed place away from the path."),
            ChangeLayout => ($"Free up space in {zone}{at}", $"Congestion was recorded {Times(pattern.EventCount)}. Move displays or stock trolleys out of the way {before}."),
            _ => ($"Check {zone} more often", $"{issue} Add a check {before}.")
        };
        return (Cut(title, 120), Cut(text, 600));
    }

    private static string Times(int count) => count == 1 ? "once" : $"{count} times";
    private static string Cut(string value, int length) => value.Length <= length ? value : value[..(length - 1)] + "…";
    private static bool CanPlan(HistoricalRecommendationEvidence pattern) =>
        pattern.Assessment?.CanPlanStaffing ?? (pattern.Source == HistoricalRecommendationReader.Events && pattern.LocalHour is not null);
    private static bool MostlyUnattended(CounterCoverage? counter) => counter is { Known: > 0 } && counter.Unattended * 2 >= counter.Known;
    private static bool Rostered(StaffingContext? staffing) => staffing is { SampleSize: > 0 } && staffing.SamplesWithoutSchedule * 2 < staffing.SampleSize;
}

public sealed partial class RecommendationWork
{
    private const string RulesModel = "standard-wording";
    private readonly Dictionary<(Guid Id, DateTime? ReviewedAt), FollowUp?> followUps = [];

    private static RecommendationContext Facts(HistoricalAnalysisGroup group, StaffingContext? staffing, FollowUp? previous)
    {
        var peak = Peak(group.Evidence);
        var rows = peak is null || group.Evidence.Source != HistoricalRecommendationReader.Events ? group.Rows
            : group.Rows.Where(row => row.LocalHour == peak).ToArray();
        var known = rows.Where(row => row.Attended.HasValue).ToArray();
        var counter = known.Length == 0 ? null : new CounterCoverage(known.Count(row => row.Attended == false), known.Length);
        var top = group.Rows.Where(row => !string.IsNullOrWhiteSpace(row.Title)).GroupBy(row => row.Title!.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).FirstOrDefault();
        var main = top is not null && top.Count() * 2 >= group.Rows.Length ? new MainIssue(top.Key, top.Count()) : null;
        return new(RecommendationPlaybook.Suggest(group.Evidence, staffing, counter), main, counter, previous);
    }

    private static T? ReadPart<T>(string? json, string name) where T : class
    {
        if (json is null) return null;
        try
        {
            using var data = System.Text.Json.JsonDocument.Parse(json);
            return data.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && data.RootElement.TryGetProperty(name, out var part)
                && part.ValueKind == System.Text.Json.JsonValueKind.Object ? System.Text.Json.JsonSerializer.Deserialize<T>(part, Json) : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private DateOnly LocalDay(DateTime utc) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), calendar.TimeZone));

    private ActionPlan? PlanFor(Recommendation row, RecommendationDecision request, DateTime now)
    {
        if (ReadHistorical(row) is not { } history) return null;
        var days = request.ReviewAfterDays ?? RecommendationPlaybook.DefaultReviewDays;
        var action = request.Action?.Trim().ToUpperInvariant()
            ?? ReadPart<RecommendationContext>(row.SupportingDataJson, "context")?.Action
            ?? RecommendationPlaybook.Suggest(history.Evidence, history.Staffing, null);
        if (!RecommendationPlaybook.Options(history.Evidence).Contains(action) || days is < 7 or > 60)
            throw new ApplicationException("RECOMMENDATION_ACTION", "Choose a listed action and a review in 7–60 days.", 422);
        if (action == RecommendationPlaybook.Other && string.IsNullOrWhiteSpace(request.Reason))
            throw new ApplicationException("RECOMMENDATION_ACTION", "Describe the action you will take.", 422);
        // The review day itself is not counted, so the period holds only complete days.
        return new(action, LocalDay(now).AddDays(days + 1));
    }

    /// <summary>Compares equal numbers of complete days before and after acceptance. It is an observation, not proof of a cause.</summary>
    private async Task<FollowUp?> Follow(Recommendation row, HistoricalRecommendationEvidence pattern, CancellationToken ct)
    {
        if (row.Status != RecommendationStatus.Accepted || row.ReviewedAt is not { } reviewed || pattern.DataScope != "LIVE"
            || ReadPart<ActionPlan>(row.SupportingDataJson, "actionPlan") is not { } plan) return null;
        var key = (row.RecommendationId, row.ReviewedAt);
        if (followUps.TryGetValue(key, out var saved)) return saved;
        var accepted = LocalDay(reviewed);
        var today = LocalDay(clock.UtcNow);
        var last = today < plan.ReviewOn ? today.AddDays(-1) : plan.ReviewOn.AddDays(-1);
        var days = last.DayNumber - accepted.DayNumber;
        var result = new FollowUp(plan.Action, plan.ReviewOn, today < plan.ReviewOn ? "WAITING" : "INSUFFICIENT", Math.Max(0, days));
        if (days > 0)
        {
            var window = new AnalyticsWindow(accepted.AddDays(-days), last, calendar.TimeZone.Id, calendar.DayStart(accepted.AddDays(-days)),
                calendar.DayStart(last.AddDays(1)), clock.UtcNow, pattern.ZoneId, [calendar.DayStart(accepted.AddDays(-days))]);
            var hour = Peak(pattern);
            bool Slot(DateTime utc) => hour is null || TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), calendar.TimeZone).Hour == hour;
            var times = (await historical.Times(row.SupermarketId, window, pattern, ct)).Where(Slot).Select(LocalDay).ToArray();
            var before = times.Count(day => day < accepted);
            var after = times.Count(day => day > accepted);
            result = result with { Before = before, After = after };
            if (today >= plan.ReviewOn && before + after > 0 && await Observed(pattern, window, accepted, days, Slot, ct))
                result = result with { Status = after <= before * 0.8 ? "IMPROVED" : "STILL_HAPPENING" };
        }
        return followUps[key] = result;
    }

    /// <summary>No Events while the camera was off is not an improvement. Incidents come from people, so they need no camera.</summary>
    private async Task<bool> Observed(HistoricalRecommendationEvidence pattern, AnalyticsWindow window, DateOnly accepted, int days,
        Func<DateTime, bool> slot, CancellationToken ct)
    {
        if (pattern.Source != HistoricalRecommendationReader.Events) return true;
        var seen = (await historical.Traffic(pattern.ZoneId, window, ct)).Where(row => row.ZoneId == pattern.ZoneId && slot(row.BucketUtc))
            .Select(row => LocalDay(row.BucketUtc)).Distinct().ToArray();
        return seen.Count(day => day < accepted) * 5 >= days * 4 && seen.Count(day => day > accepted) * 5 >= days * 4;
    }

    /// <summary>Issues the Manager declined stay hidden until they get worse after that decision.</summary>
    private async Task<HashSet<HistoricalRecommendationEvidence>> Declined(Guid supermarketId, IEnumerable<HistoricalAnalysisGroup> groups, CancellationToken ct)
    {
        var rows = (await store.List<Recommendation>(row => row.SupermarketId == supermarketId && row.EventId == null, ct))
            .OrderByDescending(row => row.GeneratedAt).Select(row => (Row: row, Data: ReadHistorical(row))).Where(item => item.Data is not null).ToArray();
        var hidden = new HashSet<HistoricalRecommendationEvidence>();
        foreach (var group in groups)
        {
            var pattern = group.Evidence;
            var (row, data) = rows.FirstOrDefault(item => item.Data!.Value.Evidence is var old && old.ZoneId == pattern.ZoneId
                && old.EventType == pattern.EventType && old.Source == pattern.Source && old.DataScope == pattern.DataScope
                && (Peak(old) == Peak(pattern) || Peak(old) is null || Peak(pattern) is null));
            if (row?.Status == RecommendationStatus.Dismissed && row.ReviewedAt is { } decided
                && !GotWorse(data!.Value.Evidence, group.Rows, decided)) hidden.Add(pattern);
        }
        return hidden;
    }

    private bool GotWorse(HistoricalRecommendationEvidence declined, HistoricalRecordSample[] rows, DateTime decided)
    {
        var later = rows.Where(row => row.RecordedAt > decided).ToArray();
        if (declined.Assessment is { CriticalCount: 0 } && later.Any(row => OperationalRules.IsCritical(row, declined.Source == HistoricalRecommendationReader.Events)))
            return true;
        var recent = later.Count(row => row.RecordedAt > clock.UtcNow.AddDays(-7));
        return recent >= 3 && recent >= 2 * 7.0 * declined.EventCount / declined.PeriodDays;
    }
}
