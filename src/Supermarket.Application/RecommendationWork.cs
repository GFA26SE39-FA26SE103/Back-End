using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record RecommendationQuery(string? Status = null, Guid? ZoneId = null, int Page = 1, int PageSize = 50);
public sealed record OperatorRecommendationQuery(Guid? ZoneId = null, int Page = 1, int PageSize = 50);
public sealed record RecommendationDecision(string Decision, string? Reason = null, string? Action = null, int? ReviewAfterDays = null);
public sealed record RecommendationView(Guid RecommendationId, Guid? ZoneId, Guid? EventId, string RecommendationType,
    string Title, string Description, string Status, DateTime GeneratedAt, DateTime? ExpiresAt,
    Guid? ReviewedByUserId, DateTime? ReviewedAt, RecommendationDisplayEvidence? Evidence = null,
    RecommendationGuidance? Guidance = null, HistoricalRecommendationEvidence? HistoricalEvidence = null, string? HistoricalModel = null,
    string? DecisionReason = null, string? ReviewedByName = null, HistoricalSourceRecord[]? HistoricalRecords = null, StaffingContext? Staffing = null, StaffingImpact[]? Impacts = null, ActivePlan? ActivePlan = null,
    RecommendationContext? Context = null, string[]? Actions = null, ActionPlan? ActionPlan = null, FollowUp? FollowUp = null);
public sealed record RecommendationPage(RecommendationView[] Items, int Page, int PageSize, bool HasMore);
public sealed record RecommendationEventEvidence(Guid EventId, DateTime ObservedAt, DateTime UpdatedAt, DateTime ValidUntil,
    RecommendationRuleEvidence? RuleBasis = null);
public sealed record RecommendationDisplayEvidence(RecommendationSignal Signal, DateTime ObservedAt, string Confidence, int? SlaPolicyVersion);
public sealed record RecommendationGuidance(string Rationale, string[] ImmediateSteps, int RecheckAfterMinutes,
    string EscalationCondition);

public interface IRecommendationQueries
{
    Task<RecommendationPage> List(Guid supermarketId, RecommendationQuery query, DateTime now, bool forOperator, CancellationToken ct);
}

public sealed partial class RecommendationWork(ISetupStore store, IRecommendationQueries queries, ICurrentUser user, IClock clock,
    RecommendationEvidenceReader evidenceReader, IRecommendationModel model, StoreCalendar calendar,
    HistoricalRecommendationReader historical)
{
    private const string AdviceVersion = "manager-prevention-v10";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<HistoricalRecommendationResult> Analyze(HistoricalRecommendationQuery query, CancellationToken ct) =>
        GenerateHistoricalCore(query with { Source = query.Source ?? HistoricalRecommendationReader.Both }, ct, true);

    public Task<HistoricalRecommendationResult> GenerateHistorical(HistoricalRecommendationQuery query, CancellationToken ct) =>
        GenerateHistoricalCore(query, ct, false);

    private async Task<HistoricalRecommendationResult> GenerateHistoricalCore(HistoricalRecommendationQuery query, CancellationToken ct, bool analysisMode)
    {
        UseCase.Manager(user);
        var source = query.Source?.Trim().ToUpperInvariant() ?? HistoricalRecommendationReader.Events;
        if (source is not (HistoricalRecommendationReader.Events or HistoricalRecommendationReader.Incidents or HistoricalRecommendationReader.Both))
            throw new ApplicationException("INVALID_RECOMMENDATION_SOURCE", "Choose Events, Incidents or both.", 400);
        var dataScope = query.DataScope?.Trim().ToUpperInvariant() ?? "LIVE";
        if (dataScope is not ("LIVE" or "RECORDED"))
            throw new ApplicationException("INVALID_RECOMMENDATION_SCOPE", "Choose operational data or recorded demo video.", 400);
        var window = await AnalyticsWindowResolver.Resolve(new(query.From, query.To, query.ZoneId), store, clock, calendar, ct);
        var supermarketId = await StoreId(ct);
        var analysis = await historical.Analyze(supermarketId, window, source, dataScope, ct);
        var summary = analysis.Summary;
        if (analysisMode && summary.Events.Total + summary.Incidents.Total == 0)
            return new([], "NO_DATA", summary);
        var actionable = analysis.Groups.Where(group => group.Actionable).ToArray();
        if (actionable.Length == 0)
            return new([], "NO_RECURRING_PATTERN", summary);
        var declined = await Declined(supermarketId, actionable, ct);
        var patterns = actionable.Select(group => group.Evidence).Where(pattern => !declined.Contains(pattern)).Take(8).ToArray();
        if (patterns.Length == 0)
            return new([], "ALL_DECLINED", summary);

        var now = clock.UtcNow;
        var groups = analysis.Groups.Where(g => patterns.Contains(g.Evidence)).ToDictionary(g => g.Evidence);
        var staffing = await StaffingSignals(window, groups.Values, ct);
        StaffingContext? Context(HistoricalRecommendationEvidence p) => staffing.GetValueOrDefault(groups[p].Records[0].RecordId);
        var tried = new Dictionary<HistoricalRecommendationEvidence, FollowUp>();
        var existing = await ReadAiHistory(supermarketId, patterns, Context, groups, tried, ct);
        // Standard wording is replaced once AI answers again.
        var missing = patterns.Where(pattern => !existing.TryGetValue(pattern, out var match) || match.Redraft).ToArray();
        var facts = patterns.ToDictionary(pattern => pattern, pattern => Facts(groups[pattern], Context(pattern), tried.GetValueOrDefault(pattern)));
        RecommendationView Suggestion(AdviceMatch match, HistoricalRecommendationEvidence pattern) =>
            View(match.Row, now) with { ActivePlan = match.Plan, Impacts = match.Impacts, FollowUp = match.FollowUp, HistoricalEvidence = pattern,
                HistoricalRecords = groups[pattern].Records, Staffing = Context(pattern) };
        if (missing.Length == 0 && !existing.Values.Any(m => m.Refresh))
            return new(patterns.Select(pattern => Suggestion(existing[pattern], pattern)).ToArray(), null, summary);

        var signals = missing.Select((pattern, index) => new HistoricalRecommendationSignal(index, pattern.Source, pattern.EventType,
            HistoricalRecommendationReader.ActionFor(pattern), pattern.LocalHour, pattern.EventCount,
            pattern.DaysWithEvents, pattern.PeriodDays, staffing.GetValueOrDefault(groups[pattern].Records[0].RecordId), pattern.Assessment,
            facts[pattern].Action, facts[pattern].Counter, facts[pattern].Previous)).ToArray();
        HistoricalRecommendationDrafts drafts;
        var unavailable = false;
        try { drafts = signals.Length == 0 ? new("", []) : await model.DraftHistorical(signals, ct); }
        catch (ApplicationException error) when (analysisMode && error.Status == 503 && error.Code.StartsWith("RECOMMENDATION_AI_", StringComparison.Ordinal))
        {
            unavailable = true;
            drafts = new(RulesModel, []);
        }
        if ((signals.Length > 0 && string.IsNullOrWhiteSpace(drafts.Model))
            || drafts.Recommendations.Select(draft => draft.CandidateIndex).Distinct().Count() != drafts.Recommendations.Length
            || drafts.Recommendations.Any(draft => draft.CandidateIndex < 0 || draft.CandidateIndex >= missing.Length
                || draft.Title?.Trim() is not { Length: > 0 and <= 120 }
                || draft.Description?.Trim() is not { Length: > 0 and <= 600 }))
        {
            if (!analysisMode) throw new ApplicationException("RECOMMENDATION_AI_INVALID_RESPONSE", "The recommendation model returned invalid historical advice.", 503);
            unavailable = true;
            drafts = new(RulesModel, []);
        }
        var generated = drafts.Recommendations.ToDictionary(draft => missing[draft.CandidateIndex]);

        return await store.Transaction<HistoricalRecommendationResult>(async () =>
        {
            var currentPatterns = await ReadTopPatterns(supermarketId, window, source, dataScope, declined, ct);
            if (!patterns.SequenceEqual(currentPatterns))
                return new([], "EVIDENCE_CHANGED", summary);

            var savedAt = clock.UtcNow;
            var refreshed = await StaffingSignals(window, groups.Values, ct);
            if (staffing.Any(pair => refreshed.GetValueOrDefault(pair.Key) != pair.Value))
                return new([], "EVIDENCE_CHANGED", summary);
            var persisted = await ReadAiHistory(supermarketId, patterns, Context, groups, [], ct);
            var result = new List<RecommendationView>(patterns.Length);
            foreach (var pattern in patterns)
            {
                if (!persisted.TryGetValue(pattern, out var match))
                {
                    var written = generated.GetValueOrDefault(pattern);
                    if (written is null && !analysisMode) continue;
                    var draft = written ?? Standard(pattern);
                    var row = new Recommendation
                    {
                        RecommendationId = Guid.NewGuid(), SupermarketId = supermarketId, ZoneId = pattern.ZoneId,
                        RecommendationType = HistoricalRecommendationReader.ActionFor(pattern),
                        GeneratedAt = savedAt, ExpiresAt = null,
                        Title = draft.Title.Trim(), Description = draft.Description.Trim(),
                        SupportingDataJson = JsonSerializer.Serialize(new { HistoricalEvidence = pattern,
                            HistoricalRecords = groups[pattern].Records,
                            Staffing = staffing.GetValueOrDefault(groups[pattern].Records[0].RecordId),
                            HistoricalModel = written is null ? RulesModel : drafts.Model, drafts.ReasoningEffort, AdviceVersion,
                            Context = facts[pattern] }, Json)
                    };
                    await store.Add(row, ct);
                    match = new(row);
                }
                else if (match.Refresh || match.Redraft && generated.ContainsKey(pattern))
                {
                    var data = System.Text.Json.Nodes.JsonNode.Parse(match.Row.SupportingDataJson!)!.AsObject();
                    data["historicalEvidence"] = JsonSerializer.SerializeToNode(pattern, Json);
                    data["historicalRecords"] = JsonSerializer.SerializeToNode(groups[pattern].Records, Json);
                    data["staffing"] = JsonSerializer.SerializeToNode(Context(pattern), Json);
                    var context = facts[pattern];
                    if (generated.TryGetValue(pattern, out var draft))
                    {
                        (match.Row.Title, match.Row.Description) = (draft.Title.Trim(), draft.Description.Trim());
                        data["historicalModel"] = drafts.Model;
                    }
                    else if (match.Redraft)
                        (match.Row.Title, match.Row.Description) = RecommendationPlaybook.Write(pattern, Context(pattern), context);
                    else if (ReadPart<RecommendationContext>(match.Row.SupportingDataJson, "context") is { } saved)
                        // The saved text describes the saved step, so keep them together.
                        context = context with { Action = saved.Action, Previous = saved.Previous };
                    data["context"] = JsonSerializer.SerializeToNode(context, Json);
                    match.Row.SupportingDataJson = data.ToJsonString();
                    await store.Update(match.Row, ct);
                }
                result.Add(Suggestion(match, pattern));
            }
            return new(result.ToArray(), unavailable ? "AI_UNAVAILABLE" : result.Count == 0 ? "NO_SUPPORTED_RECOMMENDATION" : null, summary);
        }, ct);

        HistoricalRecommendationDraft Standard(HistoricalRecommendationEvidence pattern)
        {
            var (title, description) = RecommendationPlaybook.Write(pattern, Context(pattern), facts[pattern]);
            return new(0, title, description);
        }
    }

    private async Task<HistoricalRecommendationEvidence[]> ReadTopPatterns(Guid supermarketId, AnalyticsWindow window, string source, string dataScope,
        HashSet<HistoricalRecommendationEvidence> declined, CancellationToken ct) =>
        (await historical.Read(supermarketId, window, source, ct, dataScope)).Where(pattern => !declined.Contains(pattern)).Take(8).ToArray();

    private static bool IsCurrentAdvice(string? json)
    {
        if (json is null) return false;
        try
        {
            using var data = JsonDocument.Parse(json);
            return data.RootElement.TryGetProperty("adviceVersion", out var version) && version.GetString() == AdviceVersion;
        }
        catch (JsonException) { return false; }
    }

    public Task<RecommendationGenerationResult> Generate(GenerateRecommendationRequest request, CancellationToken ct)
    {
        UseCase.Manager(user);
        throw new ApplicationException("LIVE_RECOMMENDATION_RETIRED",
            "Generate improvement recommendations from historical Events or Incidents instead.", 410);
    }

    public Task<RecommendationPage> List(RecommendationQuery query, CancellationToken ct)
    {
        UseCase.Manager(user);
        return ListScoped(query, forOperator: false, ct);
    }

    public Task<RecommendationPage> ListAccepted(OperatorRecommendationQuery query, CancellationToken ct)
    {
        UseCase.Operator(user);
        return ListScoped(new(RecommendationStatus.Accepted, query.ZoneId, query.Page, query.PageSize), forOperator: true, ct);
    }

    private async Task<RecommendationPage> ListScoped(RecommendationQuery query, bool forOperator, CancellationToken ct)
    {
        var status = query.Status?.Trim().ToUpperInvariant();
        if (status is not (null or RecommendationStatus.Available or RecommendationStatus.Deferred or RecommendationStatus.Accepted
            or RecommendationStatus.Dismissed or RecommendationStatus.Expired)
            || query.ZoneId == Guid.Empty || query.Page is < 1 or > 10000 || query.PageSize is < 1 or > 100)
            throw new ApplicationException("INVALID_RECOMMENDATION_QUERY", "Use a valid status or zone ID, page 1–10000 and pageSize 1–100.", 400);

        var supermarketId = await StoreId(ct);
        return await queries.List(supermarketId, query with { Status = status }, clock.UtcNow, forOperator, ct);
    }

    public async Task<RecommendationView> Get(Guid id, CancellationToken ct)
    {
        UseCase.Manager(user);
        var row = await Find(id, await StoreId(ct), ct);
        return await ReviewedView(row, ct);
    }

    public async Task<RecommendationView> GetAccepted(Guid id, CancellationToken ct)
    {
        UseCase.Operator(user);
        var row = await Find(id, await StoreId(ct), ct);
        return View(UseCase.Found(row.Status == RecommendationStatus.Accepted
            && row.RecommendationType is not (HistoricalRecommendationReader.ReviewCoverage
                or HistoricalRecommendationReader.InspectZone or HistoricalRecommendationReader.ReviewIncidentPrevention) ? row : null), clock.UtcNow);
    }

    public Task<RecommendationView> Decide(Guid id, RecommendationDecision request, CancellationToken ct)
    {
        UseCase.Manager(user);
        return store.Transaction(async () =>
        {
            var supermarketId = await StoreId(ct);
            var row = await Find(id, supermarketId, ct);
            var now = clock.UtcNow;
            var reason = ValidateDecision(row, request, now);
            if (request.Decision == RecommendationStatus.Accepted)
            {
                RecommendationEventEvidence? eventEvidence = null;
                if (ReadHistorical(row) is { } history)
                {
                    var pattern = history.Evidence;
                    if ((await PlanState(pattern, ct)).Active != null)
                        throw new ApplicationException("STAFFING_DUPLICATE", "This issue already has a staffing plan. Open Schedule.", 409);
                    var window = await AnalyticsWindowResolver.Resolve(new(pattern.From, pattern.To, pattern.FilterZoneId),
                        store, clock, calendar, ct);
                    if (!(await historical.Read(supermarketId, window with { ZoneId = pattern.ZoneId }, pattern.Source, ct, pattern.DataScope, pattern.EvidenceVersion))
                        .Any(current => (current with { FilterZoneId = pattern.FilterZoneId }) == pattern))
                        throw EvidenceUnavailable();
                }
                else
                {
                    eventEvidence = await RevalidateEvent(row, supermarketId, ct);
                }
                now = clock.UtcNow;
                ValidateDecision(row, request, now);
                if (eventEvidence is { } evidence && (evidence.ObservedAt > row.GeneratedAt || row.GeneratedAt > now || now >= evidence.ValidUntil))
                    throw EvidenceUnavailable();
            }

            var action = request.Decision == RecommendationStatus.Accepted ? PlanFor(row, request, now) : null;
            var zoneName = row.ZoneId is { } auditZoneId ? (await store.Find<Zone>(auditZoneId, ct))?.Name : null;
            var before = JsonSerializer.Serialize(new { row.Status, row.ReviewedByUserId, row.ReviewedAt }, Json);
            row.Status = request.Decision;
            row.ReviewedByUserId = user.UserId;
            row.ReviewedAt = now;
            if (action is not null)
            {
                var data = System.Text.Json.Nodes.JsonNode.Parse(row.SupportingDataJson!)!.AsObject();
                data["actionPlan"] = JsonSerializer.SerializeToNode(action, Json);
                row.SupportingDataJson = data.ToJsonString();
            }
            await store.Update(row, ct);
            await store.Add(new AuditLog
            {
                AuditLogId = Guid.NewGuid(), UserId = user.UserId, Action = "RECOMMENDATION_DECISION",
                EntityType = "Recommendation", EntityId = row.RecommendationId, Reason = reason,
                OldValuesJson = before, NewValuesJson = JsonSerializer.Serialize(new { entityName = row.Title, zoneName, row.Status, row.ReviewedByUserId, row.ReviewedAt, action }, Json),
                ResultStatus = "SUCCESS", CreatedAt = now
            }, ct);
            var reviewer = user.UserId is { } reviewerId ? await store.Find<UserAccount>(reviewerId, ct) : null;
            return View(row, now) with { DecisionReason = reason, ReviewedByName = reviewer?.FullName,
                FollowUp = ReadHistorical(row) is { } accepted ? await Follow(row, accepted.Evidence, ct) : null };
        }, ct);
    }

    private async Task<RecommendationView> ReviewedView(Recommendation row, CancellationToken ct)
    {
        var audit = (await store.List<AuditLog>(entry => entry.EntityId == row.RecommendationId
            && entry.EntityType == "Recommendation" && entry.Action == "RECOMMENDATION_DECISION"
            && entry.ResultStatus == "SUCCESS", ct)).OrderByDescending(entry => entry.CreatedAt).FirstOrDefault(entry => MatchesDecision(entry.NewValuesJson, row.Status));
        var reviewer = row.ReviewedByUserId is { } reviewerId ? await store.Find<UserAccount>(reviewerId, ct) : null;
        var view = View(row, clock.UtcNow);
        var impacts = row.Status == RecommendationStatus.Accepted && view.HistoricalEvidence is { } history
            ? await Impacts(row, history, ct) : null;
        ActivePlan? plan = null;
        if (impacts is { Length: > 0 })
        {
            if (impacts.FirstOrDefault(i => i.Status is "PENDING" or "SCHEDULED" or "MONITORING") is { } current)
                plan = new(row.RecommendationId, current.WorkDate, current.Role, current.Target, current.Status);
        }
        else if (view.HistoricalEvidence is { } issue)
            plan = (await PlanState(issue, ct)).Active;
        return view with { DecisionReason = audit?.Reason, ReviewedByName = reviewer?.FullName,
            ActivePlan = plan, Impacts = impacts,
            FollowUp = impacts is not { Length: > 0 } && view.HistoricalEvidence is { } followed ? await Follow(row, followed, ct) : null };
    }

    private static bool MatchesDecision(string? json, string status)
    {
        if (json is null) return false;
        try
        {
            using var data = JsonDocument.Parse(json);
            return data.RootElement.TryGetProperty("status", out var value) && value.GetString() == status;
        }
        catch (JsonException) { return false; }
    }

    private async Task<Guid> StoreId(CancellationToken ct)
    {
        var supermarkets = await store.List<Domain.Supermarket>(ct: ct);
        if (supermarkets.Count != 1)
            throw new ApplicationException("RECOMMENDATION_SCOPE_UNAVAILABLE", "A single configured supermarket is required.", 503);
        return supermarkets[0].SupermarketId;
    }

    private async Task<Recommendation> Find(Guid id, Guid supermarketId, CancellationToken ct)
    {
        var row = await store.Find<Recommendation>(id, ct);
        return UseCase.Found(row?.SupermarketId == supermarketId ? row : null);
    }

    private static string? ValidateDecision(Recommendation row, RecommendationDecision request, DateTime now)
    {
        try { return RecommendationLifecycle.ValidateDecision(ReviewStatus(row), request.Decision, request.Reason, ReviewExpiry(row), now); }
        catch (DomainException error) when (error.Code is "INVALID_TRANSITION" or "RECOMMENDATION_EXPIRED")
        { throw new ApplicationException(error.Code, error.Message); }
    }

    private async Task<RecommendationEventEvidence> RevalidateEvent(Recommendation row, Guid supermarketId, CancellationToken ct)
    {
        var evidence = ReadEvidence(row.SupportingDataJson);
        if (evidence is null || row.EventId != evidence.EventId || row.ZoneId is not { } zoneId
            || await store.Find<OperationalEvent>(evidence.EventId, ct) is not { } ev
            || ev.Status != "ACTIVE" || ev.ClearedAt is not null || ev.ZoneId != zoneId
            || await store.Find<Zone>(zoneId, ct) is not { } zone
            || await store.Find<Floor>(zone.FloorId, ct) is not { } floor || floor.SupermarketId != supermarketId)
            throw EvidenceUnavailable();

        if (evidence.RuleBasis is { } basis)
        {
            if (ev.LastObservedAt < evidence.ObservedAt || await evidenceReader.Read(ev, ct) is not { } current || current.Basis != basis)
                throw EvidenceUnavailable();
        }
        else if (ev.LastObservedAt != evidence.ObservedAt || ev.UpdatedAt != evidence.UpdatedAt)
            throw EvidenceUnavailable();

        return evidence;
    }

    private static RecommendationEventEvidence? ReadEvidence(string? json)
    {
        if (json is null) return null;
        try
        {
            using var data = JsonDocument.Parse(json);
            return data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("eventEvidence", out var evidence)
                ? evidence.Deserialize<RecommendationEventEvidence>(Json) : null;
        }
        catch (JsonException) { return null; }
    }

    private static (HistoricalRecommendationEvidence Evidence, string? Model, StaffingContext? Staffing)? ReadHistorical(Recommendation row)
    {
        if (row.EventId is not null || row.SupportingDataJson is null
            || row.RecommendationType is not (HistoricalRecommendationReader.ReviewCoverage or HistoricalRecommendationReader.InspectZone
                or HistoricalRecommendationReader.ReviewIncidentPrevention))
            return null;
        try
        {
            using var data = JsonDocument.Parse(row.SupportingDataJson);
            var root = data.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("historicalEvidence", out var evidence)
                || evidence.Deserialize<HistoricalRecommendationEvidence>(Json) is not { } pattern
                || pattern.ZoneId != row.ZoneId)
                return null;
            // Existing event-only rows predate the source field.
            pattern = pattern with { Source = pattern.Source ?? HistoricalRecommendationReader.Events, DataScope = pattern.DataScope ?? "LEGACY" };
            if (pattern.Source is not (HistoricalRecommendationReader.Events or HistoricalRecommendationReader.Incidents)
                || pattern.DataScope is not ("LIVE" or "RECORDED" or "LEGACY")
                || pattern.RuleVersion is not (null or HistoricalRecommendationReader.IndependentEpisodesVersion
                    or HistoricalRecommendationReader.SixTriggerVersion or HistoricalRecommendationReader.OperationalVersion)
                || (pattern.RuleVersion is HistoricalRecommendationReader.SixTriggerVersion or HistoricalRecommendationReader.OperationalVersion) != (pattern.Assessment is not null)
                || pattern.LocalHour is < 0 or > 23
                || (pattern.Source == HistoricalRecommendationReader.Incidents && pattern.LocalHour is not null)
                || (pattern.RuleVersion is null && pattern.Source == HistoricalRecommendationReader.Events && pattern.LocalHour is null)
                || HistoricalRecommendationReader.ActionFor(pattern) != row.RecommendationType)
                return null;
            var model = root.TryGetProperty("historicalModel", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
            var staffing = root.TryGetProperty("staffing", out var context) && context.ValueKind == JsonValueKind.Object
                ? context.Deserialize<StaffingContext>(Json) : null;
            return (pattern, string.IsNullOrWhiteSpace(model) ? null : model, staffing);
        }
        catch (JsonException) { return null; }
    }

    private static ApplicationException EvidenceUnavailable() => new("RECOMMENDATION_EVIDENCE_UNAVAILABLE",
        "The source evidence is unavailable or has changed. Request a new recommendation before accepting.");

    private static RecommendationDisplayEvidence? DisplayEvidence(string? json)
    {
        if (ReadEvidence(json) is not { RuleBasis: not null } evidence) return null;
        try
        {
            using var data = JsonDocument.Parse(json!);
            var root = data.RootElement;
            if (!root.TryGetProperty("currentSignal", out var signal) || signal.Deserialize<RecommendationSignal>(Json) is not { } value
                || !root.TryGetProperty("confidence", out var confidence) || confidence.ValueKind != JsonValueKind.String
                || confidence.GetString() is not ("MEDIUM" or "HIGH")) return null;
            return new(value, evidence.ObservedAt, confidence.GetString()!, evidence.RuleBasis.PolicyVersion);
        }
        catch (JsonException) { return null; }
    }

    private static RecommendationGuidance? DisplayGuidance(string? json)
    {
        if (json is null) return null;
        try
        {
            using var data = JsonDocument.Parse(json);
            var root = data.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("guidance", out var guidance)
                ? guidance.Deserialize<RecommendationGuidance>(Json) : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool Historical(Recommendation row) => row.EventId is null
        && HistoricalRecommendationReader.RecommendationTypes.Contains(row.RecommendationType);
    private static string ReviewStatus(Recommendation row) => Historical(row) && row.Status == RecommendationStatus.Expired
        ? RecommendationStatus.Available : row.Status;
    private static DateTime? ReviewExpiry(Recommendation row) => Historical(row) ? null : row.ExpiresAt;

    public static RecommendationView View(Recommendation row, DateTime now)
    {
        var history = ReadHistorical(row);
        return new(row.RecommendationId, row.ZoneId, row.EventId, row.RecommendationType, row.Title, row.Description,
            RecommendationLifecycle.EffectiveStatus(ReviewStatus(row), ReviewExpiry(row), now), DateTime.SpecifyKind(row.GeneratedAt, DateTimeKind.Utc),
            Utc(ReviewExpiry(row)), row.ReviewedByUserId, Utc(row.ReviewedAt), DisplayEvidence(row.SupportingDataJson),
            DisplayGuidance(row.SupportingDataJson), history?.Evidence, history?.Model, HistoricalRecords: ReadHistoricalRecords(row.SupportingDataJson), Staffing: history?.Staffing,
            Context: history is null ? null : ReadPart<RecommendationContext>(row.SupportingDataJson, "context")
                ?? new(RecommendationPlaybook.Suggest(history.Value.Evidence, history.Value.Staffing, null)),
            Actions: history is null ? null : RecommendationPlaybook.Options(history.Value.Evidence),
            ActionPlan: ReadPart<ActionPlan>(row.SupportingDataJson, "actionPlan"));
    }

    private static HistoricalSourceRecord[]? ReadHistoricalRecords(string? json)
    {
        if (json is null) return null;
        try
        {
            using var data = JsonDocument.Parse(json);
            return data.RootElement.TryGetProperty("historicalRecords", out var records)
                ? records.Deserialize<HistoricalSourceRecord[]>(Json)?.Take(100).ToArray() : null;
        }
        catch (JsonException) { return null; }
    }

    private static DateTime? Utc(DateTime? value) => value is { } date ? DateTime.SpecifyKind(date, DateTimeKind.Utc) : null;
}
