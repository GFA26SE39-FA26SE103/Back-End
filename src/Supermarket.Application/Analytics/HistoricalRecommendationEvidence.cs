using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Supermarket.Application;

public sealed record HistoricalRecordSample(Guid ZoneId, string ZoneName, string TypeCode, string TypeName, DateTime RecordedAt,
    Guid RecordId = default, string Status = "CLEARED", bool Eligible = true, string SourceKind = "LIVE", string? SourceMetadata = null,
    string? Priority = null, DateTime? ClearedAt = null, string? IncidentSla = null,
    string? Title = null, bool? Attended = null, int LocalHour = 0);

public sealed record HistoricalRecommendationQuery(DateOnly? From = null, DateOnly? To = null, Guid? ZoneId = null, string? Source = null,
    string? DataScope = null);

public sealed record HistoricalRecommendationEvidence(DateOnly From, DateOnly To, string TimeZone, Guid? FilterZoneId,
    Guid ZoneId, string ZoneName, string EventType, string EventTypeName, int? LocalHour, int EventCount, int DaysWithEvents,
    string Source = HistoricalRecommendationReader.Events, string DataScope = "LEGACY", string? RecordFingerprint = null,
    string? RuleVersion = null, OperationalAssessment? Assessment = null)
{
    public int PeriodDays => To.DayNumber - From.DayNumber + 1;
    public string EvidenceVersion => RuleVersion ?? (DataScope == "LEGACY" ? "historical-pattern-v1" : "historical-pattern-v2");
}

public sealed record HistoricalSourceRecord(Guid RecordId, string Source, string TypeName, string ZoneName,
    DateTime RecordedAt, string Status, string SourceKind);
public sealed record HistoricalAnalysisGroup(HistoricalRecommendationEvidence Evidence, HistoricalSourceRecord[] Records, bool Recurring)
{
    internal HistoricalRecordSample[] Rows { get; init; } = [];
    public bool Actionable => Evidence.Assessment is { } assessment ? assessment.Trigger != "MONITOR" : Recurring;
}
public sealed record HistoricalSourceTotals(int Total, int Eligible);
public sealed record HistoricalAnalysisSummary(DateOnly From, DateOnly To, string TimeZone, DateTime GeneratedAt,
    bool IncludesToday, string Source, string DataScope, HistoricalSourceTotals Events, HistoricalSourceTotals Incidents,
    int ExcludedRecorded, int ExcludedUnknown, int RecurringPatterns, HistoricalAnalysisGroup[] Groups, int ActionableGroups = 0);
public sealed record HistoricalAnalysis(HistoricalAnalysisSummary Summary, HistoricalAnalysisGroup[] Groups);
public sealed record HistoricalRecommendationResult(RecommendationView[] Recommendations, string? Reason, HistoricalAnalysisSummary? Summary = null);

public interface IHistoricalRecommendationQueries
{
    Task<IReadOnlyList<TrafficSample>> Traffic(Guid zone, AnalyticsWindow window, CancellationToken ct) => Task.FromResult<IReadOnlyList<TrafficSample>>([]);
    IAsyncEnumerable<HistoricalRecordSample> ClearedEvents(Guid supermarketId, AnalyticsWindow window);
    IAsyncEnumerable<HistoricalRecordSample> RecordedIncidents(Guid supermarketId, AnalyticsWindow window);
    IAsyncEnumerable<HistoricalRecordSample> AllEvents(Guid supermarketId, AnalyticsWindow window) => ClearedEvents(supermarketId, window);
    IAsyncEnumerable<HistoricalRecordSample> AllIncidents(Guid supermarketId, AnalyticsWindow window) => RecordedIncidents(supermarketId, window);
}

public sealed class HistoricalRecommendationReader(IHistoricalRecommendationQueries queries, StoreCalendar calendar)
{
    internal Task<IReadOnlyList<TrafficSample>> Traffic(Guid zone, AnalyticsWindow window, CancellationToken ct) => queries.Traffic(zone, window, ct);

    public const string OperationalVersion = "historical-pattern-v5";
    public const string SixTriggerVersion = "historical-pattern-v4";
    public const string IndependentEpisodesVersion = "historical-pattern-v3";
    public const string Events = "EVENTS";
    public const string Incidents = "INCIDENTS";
    public const string Both = "BOTH";
    public const string ReviewCoverage = "REVIEW_HISTORICAL_CHECKOUT_COVERAGE";
    public const string InspectZone = "INSPECT_HISTORICAL_CONGESTION";
    public const string ReviewIncidentPrevention = "REVIEW_HISTORICAL_INCIDENT_PREVENTION";

    public static string[] RecommendationTypes { get; } = [ReviewCoverage, InspectZone, ReviewIncidentPrevention];

    public static string[] SupportedEventTypes { get; } = ["LONG_QUEUE", "EXCESSIVE_WAIT", "CHECKOUT_CAPACITY", "CONGESTION"];

    public static string ActionFor(HistoricalRecommendationEvidence pattern) => pattern.Source switch
    {
        Incidents => ReviewIncidentPrevention,
        _ when pattern.EventType == "CONGESTION" => InspectZone,
        _ => ReviewCoverage
    };

    public async Task<HistoricalRecommendationEvidence[]> Read(Guid supermarketId, AnalyticsWindow window, string source, CancellationToken ct,
        string dataScope = "LIVE", string? evidenceVersion = null) => (await Analyze(supermarketId, window, source, dataScope, ct, evidenceVersion)).Groups
            .Where(group => group.Actionable).Select(group => group.Evidence).ToArray();

    public async Task<HistoricalAnalysis> Analyze(Guid supermarketId, AnalyticsWindow window, string source, string dataScope, CancellationToken ct,
        string? evidenceVersion = null)
    {
        // Revalidate archived advice under its saved contract; new analyses always use independent episodes.
        var legacy = evidenceVersion is "historical-pattern-v1" or "historical-pattern-v2";
        var operational = !legacy && evidenceVersion != IndependentEpisodesVersion;
        var groups = new Dictionary<(string Source, Guid ZoneId, string TypeCode, int? Hour), List<HistoricalRecordSample>>();
        var seen = new HashSet<(string Source, Guid RecordId)>();
        var eventTotal = 0; var eventEligible = 0; var incidentTotal = 0; var incidentEligible = 0;
        var excludedRecorded = 0; var excludedUnknown = 0;
        foreach (var kind in source == Both ? new[] { Events, Incidents } : new[] { source })
        {
            var records = kind == Events ? queries.AllEvents(supermarketId, window) : queries.AllIncidents(supermarketId, window);
            await foreach (var item in records.WithCancellation(ct))
            {
                if (!legacy && (item.RecordId == Guid.Empty || !seen.Add((kind, item.RecordId)))) continue;
                var origin = Origin(item);
                var included = dataScope == "LEGACY" || (dataScope == "RECORDED" ? origin == "RECORDED" : origin is "LIVE" or "STAFF_REPORT" or "MANUAL");
                if (!included)
                {
                    if (origin == "RECORDED") excludedRecorded++;
                    if (origin == "UNKNOWN") excludedUnknown++;
                    continue;
                }
                if (kind == Events) eventTotal++; else incidentTotal++;
                if (!item.Eligible) continue;
                if (kind == Events) eventEligible++; else incidentEligible++;
                var local = Local(item.RecordedAt);
                var key = (kind, item.ZoneId, item.TypeCode, legacy && kind == Events ? local.Hour : (int?)null);
                if (!groups.TryGetValue(key, out var rows)) groups.Add(key, rows = []);
                rows.Add(item with { SourceKind = origin, SourceMetadata = null, Attended = CounterAttended(item.SourceMetadata), LocalHour = local.Hour });
            }
        }
        var result = groups.Select(pair =>
        {
            var rows = pair.Value;
            var days = rows.Select(row => DateOnly.FromDateTime(Local(row.RecordedAt))).Distinct().Count();
            var hours = rows.Select(row => Local(row.RecordedAt).Hour).Distinct().ToArray();
            int? commonHour = pair.Key.Source == Events && hours.Length == 1 ? hours[0] : null;
            var assessment = operational ? OperationalRules.Assess(rows, pair.Key.Source == Events, window, Local, evidenceVersion == SixTriggerVersion) : null;
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows
                .Select(row => $"{row.RecordId}:{row.RecordedAt:O}:{row.Status}:{row.SourceKind}").Order(StringComparer.Ordinal)))));
            var evidence = new HistoricalRecommendationEvidence(window.From, window.To, window.TimeZone, window.ZoneId,
                pair.Key.ZoneId, rows[0].ZoneName, pair.Key.TypeCode, rows[0].TypeName, legacy ? pair.Key.Hour : commonHour, rows.Count, days,
                pair.Key.Source, dataScope, dataScope == "LEGACY" ? null : fingerprint, legacy ? null : !operational ? IndependentEpisodesVersion
                    : evidenceVersion == SixTriggerVersion ? SixTriggerVersion : OperationalVersion, assessment);
            return new HistoricalAnalysisGroup(evidence, rows.OrderByDescending(row => row.RecordedAt).ThenBy(row => row.RecordId).Take(100)
                .Select(row => new HistoricalSourceRecord(row.RecordId, pair.Key.Source, row.TypeName, row.ZoneName,
                    DateTime.SpecifyKind(row.RecordedAt, DateTimeKind.Utc), row.Status, row.SourceKind)).ToArray(),
                legacy ? days >= 2 : rows.Count >= 2) { Rows = rows.ToArray() };
        }).OrderByDescending(group => group.Actionable)
            .ThenByDescending(group => group.Evidence.Assessment?.Priority == "HIGH")
            .ThenByDescending(group => group.Evidence.Assessment?.CriticalCount)
            .ThenByDescending(group => legacy ? group.Evidence.DaysWithEvents : group.Evidence.EventCount)
            .ThenByDescending(group => legacy ? group.Evidence.EventCount : group.Evidence.DaysWithEvents)
            .ThenBy(group => group.Evidence.Source).ThenBy(group => group.Evidence.ZoneId).ThenBy(group => group.Evidence.LocalHour)
            .ThenBy(group => group.Evidence.EventType, StringComparer.Ordinal).ToArray();
        var summary = new HistoricalAnalysisSummary(window.From, window.To, window.TimeZone, window.GeneratedAt,
            window.To == DateOnly.FromDateTime(Local(window.GeneratedAt)), source, dataScope,
            new(eventTotal, eventEligible), new(incidentTotal, incidentEligible), excludedRecorded, excludedUnknown,
            result.Count(group => group.Recurring), result.Take(20).ToArray(), result.Count(group => group.Actionable));
        return new(summary, result);
    }

    /// <summary>Every eligible record time of one problem, counted under the same rules as the analysis.</summary>
    internal async Task<DateTime[]> Times(Guid supermarketId, AnalyticsWindow window, HistoricalRecommendationEvidence pattern, CancellationToken ct) =>
        (await Analyze(supermarketId, window, pattern.Source, pattern.DataScope, ct)).Groups
            .Where(group => group.Evidence.ZoneId == pattern.ZoneId && group.Evidence.EventType == pattern.EventType)
            .SelectMany(group => group.Rows).Select(row => row.RecordedAt).ToArray();

    /// <summary>Whether someone was at the counter when a checkout Event opened. Null when that was not recorded.</summary>
    public static bool? CounterAttended(string? metadata)
    {
        if (metadata is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(metadata);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(OperationalEventEvidence.OpeningCheckout, out var opening)
                && opening.ValueKind == JsonValueKind.Object && opening.TryGetProperty("staffedCounterCount", out var staffed)
                && staffed.ValueKind == JsonValueKind.Number && staffed.TryGetInt32(out var count) ? count > 0 : null;
        }
        catch (JsonException) { return null; }
    }

    private DateTime Local(DateTime value) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(value, DateTimeKind.Utc), calendar.TimeZone);

    public static string Origin(HistoricalRecordSample item)
    {
        if (item.SourceMetadata is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(item.SourceMetadata);
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("videoSourceType", out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is "LIVE" or "RECORDED" ? value.GetString()! : "UNKNOWN";
            }
            catch (JsonException) { return "UNKNOWN"; }
        }
        return item.SourceKind;
    }
}
