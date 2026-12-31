using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Persistence;
using AppDbContext = Supermarket.Infrastructure.Persistence.Scaffolded.AppDbContext;
using Xunit;

namespace Supermarket.Tests;

public sealed class ManagerRecommendationTests
{
    private static readonly DateTime Now = new(2026, 11, 12, 12, 0, 0, DateTimeKind.Utc);
    private const string Route = "/api/manager/recommendations";
    private const string OperatorRoute = "/api/operator/recommendations";

    [Fact]
    public async Task ClosedEventHistoryGeneratesAllTypesAndKeepsDecisionsWithManager()
    {
        var world = new World(); world.History.Serious = true;
        world.Event.Status = "CLEARED";
        var zoneId = world.Event.ZoneId;
        var operatorRole = new Role { RoleId = Guid.NewGuid(), Name = "OPERATOR" };
        var operatorUser = new UserAccount { UserId = Guid.NewGuid(), RoleId = operatorRole.RoleId, Status = "ACTIVE" };
        world.Store.Values.AddRange([operatorRole, operatorUser]);
        foreach (var type in HistoricalRecommendationReader.SupportedEventTypes)
        {
            world.History.Rows.Add(new(zoneId, "Checkout A", type, type, Now.AddDays(-2), Guid.NewGuid()));
            world.History.Rows.Add(new(zoneId, "Checkout A", type, type, Now.AddDays(-1), Guid.NewGuid()));
        }
        world.History.Rows.Add(new(zoneId, "Checkout A", "LONG_QUEUE", "LONG_QUEUE", Now.AddDays(-1).AddMinutes(15), Guid.NewGuid()));
        world.History.Rows.Add(new(Guid.NewGuid(), "Other zone", "LONG_QUEUE", "LONG_QUEUE", Now.AddDays(-1), Guid.NewGuid()));

        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        using var op = factory.CreateClient();
        op.DefaultRequestHeaders.Add("X-Test-Role", "OPERATOR");
        var filter = new HistoricalRecommendationQuery(new DateOnly(2026, 10, 30), new DateOnly(2026, 11, 12), zoneId);
        var denied = await op.PostAsJsonAsync(Route + "/generate-historical", filter);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var result = await GenerateHistory(manager, filter);
        Assert.Null(result.Reason);
        Assert.Equal(HistoricalRecommendationReader.SupportedEventTypes.Order(),
            result.Recommendations.Select(row => row.HistoricalEvidence!.EventType).Order());
        Assert.All(result.Recommendations, row =>
        {
            Assert.Null(row.EventId);
            Assert.Null(row.ExpiresAt);
            Assert.Equal("test-historical-model", row.HistoricalModel);
            Assert.Equal("Review the recurring condition with the team.", row.Description);
            Assert.Equal(zoneId, row.ZoneId);
            Assert.Equal(14, row.HistoricalEvidence!.PeriodDays);
            Assert.Equal(2, row.HistoricalEvidence.DaysWithEvents);
            Assert.Equal(19, row.HistoricalEvidence.LocalHour);
        });
        var queue = Assert.Single(result.Recommendations, row => row.HistoricalEvidence!.EventType == "LONG_QUEUE");
        Assert.Equal(3, queue.HistoricalEvidence!.EventCount);
        var saved = Assert.Single(world.Store.Values.OfType<Recommendation>(), row => row.RecommendationId == queue.RecommendationId);
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(saved.SupportingDataJson!)!;
        legacy["historicalEvidence"]!.AsObject().Remove("source");
        saved.SupportingDataJson = legacy.ToJsonString();
        var again = await GenerateHistory(manager, filter);
        Assert.Equal(result.Recommendations.Select(row => row.RecommendationId), again.Recommendations.Select(row => row.RecommendationId));
        Assert.Equal(0, world.Model.Calls);
        Assert.Equal(1, world.Model.HistoricalCalls);
        Assert.Equal(4, world.Model.HistoricalSignals.Length);
        Assert.Contains(world.Model.HistoricalSignals, signal => signal.Source == "EVENTS" && signal.RecordType == "LONG_QUEUE"
            && signal.RecordCount == 3 && signal.DaysWithRecords == 2 && signal.LocalHour == 19);

        using var coverage = await manager.PostAsJsonAsync($"{Route}/{queue.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        coverage.EnsureSuccessStatusCode();
        Assert.Empty(world.Store.Values.OfType<Notification>());
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync($"{OperatorRoute}/{queue.RecommendationId}")).StatusCode);

        var congestion = Assert.Single(result.Recommendations, row => row.HistoricalEvidence!.EventType == "CONGESTION");
        using var accepted = await manager.PostAsJsonAsync($"{Route}/{congestion.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        accepted.EnsureSuccessStatusCode();
        Assert.Empty(world.Store.Values.OfType<Notification>());
        Assert.Empty(world.Store.Values.OfType<NotificationRecipient>());
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync($"{OperatorRoute}/{congestion.RecommendationId}")).StatusCode);
        var reviewed = await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{congestion.RecommendationId}");
        Assert.Equal("CONGESTION", reviewed!.HistoricalEvidence!.EventType);
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
        Assert.Equal(2, world.Store.Values.OfType<AuditLog>().Count());
    }

    [Fact]
    public async Task ZoneFilterAndManagerDecisionsLeaveOperationalRecordsUntouched()
    {
        var world = new World(); world.History.Serious = true;
        var zoneA = world.Event.ZoneId;
        var zoneB = Guid.NewGuid();
        foreach (var zone in new[] { zoneA, zoneB })
            foreach (var hoursAgo in new[] { 1, 2 })
                world.History.Rows.Add(new(zone, zone == zoneA ? "A" : "B", "LONG_QUEUE", "Queue",
                    Now.AddHours(-hoursAgo), Guid.NewGuid(), SourceKind: "LIVE"));
        world.History.Rows.Add(new(zoneA, "A", "LONG_QUEUE", "Queue", Now.AddDays(-1), Guid.NewGuid(), SourceKind: "LIVE"));
        world.Store.Values.AddRange([new WorkTask(), new TaskOffer(), new Notification(), new ShiftAssignment(),
            new SlaPolicy { PolicyId = Guid.NewGuid(), Version = 3 }]);
        string OperationalSnapshot() => JsonSerializer.Serialize(world.Store.Values.Where(
            row => row is WorkTask or TaskOffer or Notification or ShiftAssignment or SlaPolicy).Cast<object>().ToArray());
        var before = OperationalSnapshot();

        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var day = DateOnly.FromDateTime(Now);
        var filter = new HistoricalRecommendationQuery(day, day, zoneA, Source: "EVENTS");
        var selected = Assert.Single((await Analyze(manager, filter)).Recommendations);
        Assert.Equal(zoneA, selected.ZoneId);
        Assert.Equal(2, selected.HistoricalEvidence!.EventCount);
        Assert.Equal(1, selected.HistoricalEvidence.DaysWithEvents);
        var all = (await Analyze(manager, filter with { ZoneId = null })).Recommendations;
        Assert.Equal(2, all.Length);
        Assert.All(all, row => Assert.Equal(2, row.HistoricalEvidence!.EventCount));
        Assert.Equal(before, OperationalSnapshot());
        var accepted = Assert.Single(all, row => row.ZoneId == zoneA);
        var dismissed = Assert.Single(all, row => row.ZoneId == zoneB);
        using var accept = await manager.PostAsJsonAsync($"{Route}/{accepted.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        accept.EnsureSuccessStatusCode();
        Assert.Equal(before, OperationalSnapshot());
        using var dismiss = await manager.PostAsJsonAsync($"{Route}/{dismissed.RecommendationId}/decision", new RecommendationDecision("DISMISSED", "Reviewed on site"));
        dismiss.EnsureSuccessStatusCode();
        Assert.Equal(before, OperationalSnapshot());
    }

    [Theory]
    [InlineData(10, "WARNING", "MONITOR")]
    [InlineData(900, "WARNING", "SERIOUS")]
    [InlineData(10, "CRITICAL", "SERIOUS")]
    public async Task SingleEventReviewCannotPlanStaffing(int seconds, string priority, string trigger)
    {
        var world = new World();
        world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue", Now.AddMinutes(-30),
            Guid.NewGuid(), Priority: priority, ClearedAt: Now.AddMinutes(-30).AddSeconds(seconds)));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        var group = Assert.Single(result.Summary!.Groups);
        Assert.False(group.Recurring);
        Assert.Equal(trigger, group.Evidence.Assessment!.Trigger);
        Assert.False(group.Evidence.Assessment.CanPlanStaffing);
        Assert.Equal(trigger == "MONITOR" ? 0 : 1, result.Recommendations.Length);
    }

    [Fact]
    public async Task CriticalIncidentCanTriggerPreventionAlone()
    {
        var world = new World();
        world.History.Incidents.Add(new(world.Event.ZoneId, "Checkout", "FALLEN_PERSON", "Fall", Now.AddMinutes(-30),
            Guid.NewGuid(), SourceKind: "STAFF_REPORT", IncidentSla: """{"priorityCode":"CRITICAL"}"""));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        Assert.Equal("SERIOUS", Assert.Single(result.Recommendations).HistoricalEvidence!.Assessment!.Trigger);
    }

    [Theory]
    [InlineData(2, 1, 120, "MONITOR", false)]
    [InlineData(3, 1, 10, "MONITOR", false)]
    [InlineData(3, 1, 120, "REPEATED", true)]
    [InlineData(3, 7, 120, "REPEATED", true)]
    [InlineData(3, 8, 120, "MONITOR", false)]
    public async Task RepeatedNeedsTheSameHourOnThreeNearbyDays(int days, int gap, int seconds, string trigger, bool plan)
    {
        var world = new World();
        foreach (var date in Enumerable.Range(0, days).Select(day => Now.AddHours(-1).AddDays(-gap * day)))
            world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue", date,
                Guid.NewGuid(), Priority: "WARNING", ClearedAt: date.AddSeconds(seconds)));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new(new(2026, 8, 15), new(2026, 11, 12)));
        var assessment = Assert.Single(result.Summary!.Groups).Evidence.Assessment!;
        Assert.Equal(trigger, assessment.Trigger);
        Assert.Equal(plan, assessment.CanPlanStaffing);
        Assert.Equal(plan ? 1 : 0, result.Recommendations.Length);
    }

    [Fact]
    public async Task AdviceSavedUnderTheSixTriggerRuleCanStillBeAccepted()
    {
        var world = new World();
        foreach (var minutes in new[] { 60, 100 })
            world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue", Now.AddMinutes(-minutes), Guid.NewGuid()));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        Assert.Empty((await Analyze(manager, new())).Recommendations);

        world.History.Serious = true;
        var item = Assert.Single((await Analyze(manager, new())).Recommendations);
        var saved = world.Store.Values.OfType<Recommendation>().Single(row => row.RecommendationId == item.RecommendationId);
        var data = System.Text.Json.Nodes.JsonNode.Parse(saved.SupportingDataJson!)!;
        var evidence = data["historicalEvidence"]!;
        evidence["ruleVersion"] = "historical-pattern-v4";
        evidence["assessment"]!["trigger"] = "CLUSTER";
        evidence["assessment"]!["priority"] = "MEDIUM";
        evidence["assessment"]!["criticalCount"] = 0;
        saved.SupportingDataJson = data.ToJsonString();
        world.History.Serious = false;
        using var accepted = await manager.PostAsJsonAsync($"{Route}/{item.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        accepted.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task WeekOverWeekSurgeUsesComparableWindows()
    {
        var world = new World();
        foreach (var offset in new[] { 1, 2, 3, 8 })
            world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue",
                Now.AddDays(-offset).AddHours(-offset), Guid.NewGuid()));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new(new(2026, 10, 30), new(2026, 11, 12)));
        var evidence = Assert.Single(result.Recommendations).HistoricalEvidence!;
        Assert.Equal("INCREASING", evidence.Assessment!.Trigger);
        Assert.Equal(3, evidence.Assessment.RecentWeek);
        Assert.Equal(1, evidence.Assessment.PreviousWeek);
        Assert.False(evidence.Assessment.CanPlanStaffing);
    }

    [Fact]
    public async Task HistoryUsesIndependentEpisodesAndRevalidatesThemBeforeAcceptance()
    {
        var world = new World(); world.History.Serious = true;
        world.Event.Status = "CLEARED";
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1), Guid.NewGuid());
        world.History.Rows.AddRange([first, first with { RecordId = Guid.NewGuid(), RecordedAt = first.RecordedAt.AddMinutes(10) }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        Assert.Equal("NO_RECURRING_PATTERN", (await GenerateHistory(manager, new(new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 12)))).Reason);
        var row = Assert.Single((await GenerateHistory(manager, new())).Recommendations);

        world.History.Rows.RemoveAt(1);
        using var change = await manager.PostAsJsonAsync($"{Route}/{row.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
        Assert.Contains("RECOMMENDATION_EVIDENCE_UNAVAILABLE", await change.Content.ReadAsStringAsync());
        Assert.Empty(world.Store.Values.OfType<AuditLog>());
    }

    [Theory]
    [InlineData("AVAILABLE", "AVAILABLE")]
    [InlineData("DEFERRED", "DEFERRED")]
    [InlineData("EXPIRED", "AVAILABLE")]
    public async Task HistoricalReviewIgnoresOldExpiryAndStillValidatesEvidence(string storedStatus, string expectedStatus)
    {
        var world = new World(); world.History.Serious = true;
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1), Guid.NewGuid());
        world.History.Rows.AddRange([first, first with { RecordId = Guid.NewGuid(), RecordedAt = Now.AddDays(-2) }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var generated = Assert.Single((await GenerateHistory(manager, new())).Recommendations);
        var saved = Assert.Single(world.Store.Values.OfType<Recommendation>(), row => row.RecommendationId == generated.RecommendationId);
        saved.ExpiresAt = Now;
        saved.Status = storedStatus;
        var detail = await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{saved.RecommendationId}");
        Assert.Null(detail!.ExpiresAt);
        Assert.Equal(expectedStatus, detail.Status);
        Assert.Equal(saved.RecommendationId, Assert.Single((await GenerateHistory(manager, new())).Recommendations).RecommendationId);
        Assert.Equal(1, world.Model.HistoricalCalls);
        var removed = world.History.Rows[1];
        world.History.Rows.RemoveAt(1);
        using var stale = await manager.PostAsJsonAsync($"{Route}/{saved.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("RECOMMENDATION_EVIDENCE_UNAVAILABLE", await stale.Content.ReadAsStringAsync());
        world.History.Rows.Add(removed);
        using var accepted = await manager.PostAsJsonAsync($"{Route}/{saved.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        accepted.EnsureSuccessStatusCode();
        Assert.Null((await accepted.Content.ReadFromJsonAsync<RecommendationView>())!.ExpiresAt);
    }

    [Theory]
    [InlineData("AVAILABLE")]
    [InlineData("DEFERRED")]
    [InlineData("EXPIRED")]
    public void HistoricalExpiryNormalizationAndFiltersTranslateToSql(string status)
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=translation_only;Integrated Security=true;TrustServerCertificate=true").Options);
        var sql = new EfRecommendationQueries(db).Query(Guid.NewGuid(), new(status), Now, false).ToQueryString();
        Assert.Contains("CASE", sql);
        Assert.Contains("expires_at", sql);
        Assert.Contains("REVIEW_HISTORICAL_CHECKOUT_COVERAGE", sql);
    }

    [Theory]
    [InlineData("declines", HttpStatusCode.OK, "NO_SUPPORTED_RECOMMENDATION")]
    [InlineData("invalid-index", HttpStatusCode.ServiceUnavailable, "RECOMMENDATION_AI_INVALID_RESPONSE")]
    [InlineData("changed", HttpStatusCode.OK, "EVIDENCE_CHANGED")]
    public async Task MissingOrInvalidAiAdviceDoesNotSaveARecommendation(string scenario, HttpStatusCode status, string reason)
    {
        var world = new World(); world.History.Serious = true;
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1), Guid.NewGuid());
        world.History.Rows.AddRange([first, first with { RecordId = Guid.NewGuid(), RecordedAt = Now.AddDays(-2) }]);
        world.Model.OnDraft = _ =>
        {
            if (scenario == "changed") world.History.Rows.Clear();
            return new("test-historical-model", scenario == "declines" ? []
                : [new(scenario == "invalid-index" ? 1 : 0, "Review checkout coverage", "Compare staffed capacity at the recurring hour.")]);
        };
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        using var response = await manager.PostAsJsonAsync(Route + "/generate-historical", new AnalyticsQuery());
        Assert.Equal(status, response.StatusCode);
        Assert.Contains(reason, await response.Content.ReadAsStringAsync());
        Assert.Equal(1, world.Model.HistoricalCalls);
        Assert.Single(world.Store.Values.OfType<Recommendation>());
    }

    [Fact]
    public async Task HistoricalAdviceWithoutModelProvenanceIsNotReusedWhenGeneratingAgain()
    {
        var world = new World(); world.History.Serious = true;
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1), Guid.NewGuid());
        world.History.Rows.AddRange([first, first with { RecordId = Guid.NewGuid(), RecordedAt = Now.AddDays(-2) }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var generated = Assert.Single((await GenerateHistory(manager, new())).Recommendations);
        var old = Assert.Single(world.Store.Values.OfType<Recommendation>(), row => row.RecommendationId == generated.RecommendationId);
        old.SupportingDataJson = JsonSerializer.Serialize(new { historicalEvidence = generated.HistoricalEvidence },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var replacement = Assert.Single((await GenerateHistory(manager, new())).Recommendations);
        Assert.NotEqual(generated.RecommendationId, replacement.RecommendationId);
        Assert.Equal("test-historical-model", replacement.HistoricalModel);
        Assert.Equal(2, world.Model.HistoricalCalls);
    }

    [Fact]
    public async Task AdviceFromTheOldHandoffPromptIsReadableButNotReused()
    {
        var world = new World(); world.History.Serious = true;
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1), Guid.NewGuid());
        world.History.Rows.AddRange([first, first with { RecordId = Guid.NewGuid(), RecordedAt = Now.AddDays(-2) }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var old = Assert.Single((await GenerateHistory(manager, new())).Recommendations);
        var saved = Assert.Single(world.Store.Values.OfType<Recommendation>(), row => row.RecommendationId == old.RecommendationId);
        var json = System.Text.Json.Nodes.JsonNode.Parse(saved.SupportingDataJson!)!;
        json.AsObject().Remove("adviceVersion");
        saved.SupportingDataJson = json.ToJsonString();
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync($"{Route}/{old.RecommendationId}")).StatusCode);
        var replacement = Assert.Single((await GenerateHistory(manager, new())).Recommendations);
        Assert.NotEqual(old.RecommendationId, replacement.RecommendationId);
        Assert.Equal(2, world.Model.HistoricalCalls);
    }

    [Fact]
    public void HistoricalQueryTranslatesWithStoreScopeAndClearedEvents()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=RecommendationTranslationOnly;Integrated Security=True;TrustServerCertificate=True").Options);
        var sql = new EfHistoricalRecommendationQueries(db).Events(Guid.NewGuid(), new AnalyticsWindow(
            new DateOnly(2026, 11, 6), new DateOnly(2026, 11, 12), "Asia/Ho_Chi_Minh", Now.AddDays(-7), Now.AddDays(1), Now, Guid.NewGuid(), []))
            .ToQueryString();
        Assert.Contains("supermarket_id", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CLEARED", sql);
        Assert.Contains("event_type_id", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LONG_QUEUE", sql);
    }

    [Fact]
    public async Task IncidentHistoryUsesRecordDatesAcrossHoursAndRecordsManagerNoteWithoutHandoff()
    {
        var world = new World(); world.History.Serious = true;
        var zoneId = world.Event.ZoneId;
        var first = new HistoricalRecordSample(zoneId, "Aisle A", "SPILL", "Spill", Now.AddDays(-2), Guid.NewGuid());
        world.History.Incidents.AddRange([first, first with { RecordId = Guid.NewGuid(), RecordedAt = Now.AddDays(-1).AddHours(2) },
            first with { RecordId = Guid.NewGuid(), ZoneId = Guid.NewGuid() }]);
        var operatorRole = new Role { RoleId = Guid.NewGuid(), Name = "OPERATOR" };
        world.Store.Values.AddRange([operatorRole, new UserAccount { UserId = Guid.NewGuid(), RoleId = operatorRole.RoleId, Status = "ACTIVE" }]);

        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        using var op = factory.CreateClient();
        op.DefaultRequestHeaders.Add("X-Test-Role", "OPERATOR");
        Assert.Equal("NO_RECURRING_PATTERN", (await GenerateHistory(manager, new(ZoneId: zoneId))).Reason);
        using var invalid = await manager.PostAsJsonAsync(Route + "/generate-historical", new HistoricalRecommendationQuery(Source: "TASKS"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var query = new HistoricalRecommendationQuery(ZoneId: zoneId, Source: "INCIDENTS");
        var recommendation = Assert.Single((await GenerateHistory(manager, query)).Recommendations);
        var evidence = recommendation.HistoricalEvidence!;
        Assert.Equal("INCIDENTS", evidence.Source);
        Assert.Equal("Spill", evidence.EventTypeName);
        Assert.Equal(2, evidence.EventCount);
        Assert.Equal(2, evidence.DaysWithEvents);
        Assert.Null(evidence.LocalHour);
        Assert.Null(recommendation.EventId);
        Assert.Equal("REVIEW_HISTORICAL_INCIDENT_PREVENTION", recommendation.RecommendationType);
        var signal = Assert.Single(world.Model.HistoricalSignals);
        Assert.Equal("INCIDENTS", signal.Source);
        Assert.Equal("SPILL", signal.RecordType);
        Assert.Null(signal.LocalHour);

        using var decision = await manager.PostAsJsonAsync($"{Route}/{recommendation.RecommendationId}/decision", new RecommendationDecision("ACCEPTED", "Inspect shelving and review spill prevention"));
        decision.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync($"{OperatorRoute}/{recommendation.RecommendationId}")).StatusCode);
        var item = await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{recommendation.RecommendationId}");
        Assert.Equal("INCIDENTS", item!.HistoricalEvidence!.Source);
        Assert.Equal("Inspect shelving and review spill prevention", item.DecisionReason);
        Assert.NotNull(item.ReviewedByUserId);
        Assert.NotNull(item.ReviewedAt);
        Assert.Equal(item.DecisionReason, Assert.Single(world.Store.Values.OfType<AuditLog>()).Reason);
        Assert.Empty(world.Store.Values.OfType<Notification>());
        Assert.Empty(world.Store.Values.OfType<NotificationRecipient>());
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
    }

    [Fact]
    public void HistoricalIncidentQueryExcludesDismissedRowsAndDoesNotProjectReportText()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=RecommendationTranslationOnly;Integrated Security=True;TrustServerCertificate=True").Options);
        var sql = new EfHistoricalRecommendationQueries(db).Incidents(Guid.NewGuid(), new AnalyticsWindow(
            new DateOnly(2026, 11, 6), new DateOnly(2026, 11, 12), "Asia/Ho_Chi_Minh", Now.AddDays(-7), Now.AddDays(1), Now, Guid.NewGuid(), []))
            .ToQueryString();
        Assert.Contains("supermarket_id", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("created_at", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<> N'DISMISSED'", sql);
        Assert.DoesNotContain("description", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("reported_by_user_id", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnalysisCombinesSourcesButKeepsTotalsAndAllRecurringZonesSeparate()
    {
        var world = new World();
        var zone = world.Event.ZoneId;
        var secondZone = Guid.NewGuid();
        foreach (var id in new[] { zone, secondZone })
            for (var day = 1; day <= 2; day++)
                world.History.Rows.Add(new(id, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-day), Guid.NewGuid(), Priority: "CRITICAL"));
        world.History.Rows.Add(new(zone, "Checkout", "LONG_QUEUE", "Long queue", Now.AddMinutes(-1), Guid.NewGuid(), "ACTIVE", false));
        world.History.Incidents.Add(new(zone, "Checkout", "SPILL", "Spill", Now.AddDays(-1), Guid.NewGuid(), "DETECTED", true, "STAFF_REPORT"));
        world.History.Incidents.Add(new(zone, "Checkout", "SPILL", "Spill", Now.AddDays(-2), Guid.NewGuid(), "DISMISSED", false, "STAFF_REPORT"));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        Assert.Equal("BOTH", result.Summary!.Source);
        Assert.Equal(new HistoricalSourceTotals(5, 4), result.Summary.Events);
        Assert.Equal(new HistoricalSourceTotals(2, 1), result.Summary.Incidents);
        Assert.Equal(2, result.Summary.RecurringPatterns);
        Assert.Equal(3, result.Summary.Groups.Length);
        Assert.Equal(2, result.Recommendations.Length);
        Assert.All(result.Recommendations, row => Assert.Equal(2, row.HistoricalRecords!.Length));
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
        Assert.Empty(world.Store.Values.OfType<AuditLog>());
    }

    [Theory]
    [InlineData("LIVE", 2, 1)]
    [InlineData("RECORDED", 1, 0)]
    public async Task AnalysisSeparatesLiveRecordedAndUnknownHistoricalSources(string scope, int events, int incidents)
    {
        var world = new World();
        HistoricalRecordSample Sample(string origin, string? metadata = null) => new(world.Event.ZoneId, "Checkout", "LONG_QUEUE",
            "Long queue", Now.AddDays(-1), Guid.NewGuid(), SourceKind: origin, SourceMetadata: metadata, Priority: "CRITICAL");
        world.History.Rows.AddRange([Sample("UNKNOWN", "{\"videoSourceType\":\"LIVE\"}"), Sample("LIVE"),
            Sample("UNKNOWN", "{\"videoSourceType\":\"RECORDED\"}"), Sample("UNKNOWN"), Sample("UNKNOWN", "not json")]);
        world.History.Incidents.Add(Sample("STAFF_REPORT"));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new(DataScope: scope));
        Assert.Equal(events, result.Summary!.Events.Total);
        Assert.Equal(incidents, result.Summary.Incidents.Total);
        Assert.Equal(2, result.Summary.ExcludedUnknown);
        Assert.Equal(scope == "LIVE" ? 1 : 0, result.Summary.ExcludedRecorded);
        Assert.Equal(events, Assert.Single(result.Recommendations).HistoricalEvidence!.EventCount);
        Assert.Equal(1, world.Model.HistoricalCalls);
    }

    [Fact]
    public async Task OneDayStillReturnsSummaryAndNoDataIsDifferentFromNoRecurrence()
    {
        var world = new World();
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        Assert.Equal("NO_DATA", (await Analyze(manager, new())).Reason);
        Assert.Equal("NO_DATA", (await Analyze(manager, new(new(2026, 11, 12), new(2026, 11, 12)))).Reason);
        world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddMinutes(-1), Guid.NewGuid()));
        var daily = await Analyze(manager, new(new(2026, 11, 12), new(2026, 11, 12)));
        Assert.Equal("NO_RECURRING_PATTERN", daily.Reason);
        Assert.Equal(1, daily.Summary!.Events.Total);
        Assert.True(daily.Summary.IncludesToday);
        Assert.Single(daily.Summary.Groups);
        Assert.Equal("NO_RECURRING_PATTERN", (await Analyze(manager, new())).Reason);
        Assert.Equal(0, world.Model.HistoricalCalls);
    }

    [Theory]
    [InlineData("RECOMMENDATION_AI_UNAVAILABLE")]
    [InlineData("RECOMMENDATION_AI_INVALID_RESPONSE")]
    [InlineData("RECOMMENDATION_AI_NOT_CONFIGURED")]
    public async Task ProviderFailureFallsBackToStandardWordingUntilAiReturns(string code)
    {
        var world = new World(); world.History.Serious = true;
        for (var day = 1; day <= 2; day++)
            world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-day), Guid.NewGuid()));
        world.Model.OnDraft = _ => throw new Supermarket.Application.ApplicationException(code, "private provider detail", 503);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        Assert.Equal("AI_UNAVAILABLE", result.Reason);
        Assert.Equal(2, result.Summary!.Events.Eligible);
        Assert.Single(result.Summary.Groups);
        Assert.Equal(2, result.Summary.Groups[0].Records.Length);
        var standard = Assert.Single(result.Recommendations);
        Assert.Equal("CHECK_COUNTER", standard.Context!.Action);
        Assert.StartsWith("Check Checkout", standard.Title);
        Assert.DoesNotContain("private provider detail", JsonSerializer.Serialize(result));
        world.Model.OnDraft = _ => new("test-model", [new(0, "Written by AI", "Check the counter at noon.")]);
        var rewritten = await Analyze(manager, new());
        Assert.Null(rewritten.Reason);
        Assert.Equal((standard.RecommendationId, "Written by AI", "test-model"), Assert.Single(rewritten.Recommendations) is var row
            ? (row.RecommendationId, row.Title, row.HistoricalModel) : default);
    }

    [Fact]
    public async Task InvalidAdviceKeepsSummaryAndChangesDuringGenerationAreExplicit()
    {
        var world = new World(); world.History.Serious = true;
        for (var day = 1; day <= 2; day++)
            world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-day), Guid.NewGuid()));
        world.Model.OnDraft = _ => new("test-model", [new(99, "invalid", "invalid")]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        Assert.Equal("AI_UNAVAILABLE", (await Analyze(manager, new())).Reason);
        world.Model.OnDraft = _ =>
        {
            world.History.Rows[0] = world.History.Rows[0] with { RecordId = Guid.NewGuid() };
            return new("test-model", [new(0, "Review queue", "Check staffed capacity.")]);
        };
        var changed = await Analyze(manager, new());
        Assert.Equal("EVIDENCE_CHANGED", changed.Reason);
        Assert.NotNull(changed.Summary);
        Assert.DoesNotContain(world.Store.Values.OfType<Recommendation>(), row => row.Title == "Review queue");
    }

    [Fact]
    public async Task SavedEvidenceLinksAreSnapshotsAndReplacementOfSameCountRecordsBlocksAcceptance()
    {
        var world = new World(); world.History.Serious = true;
        for (var day = 1; day <= 2; day++)
            world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-day), Guid.NewGuid()));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        var row = Assert.Single(result.Recommendations);
        var original = world.History.Rows[0].RecordId;
        Assert.Contains(row.HistoricalRecords!, record => record.RecordId == original);
        Assert.Equal("LIVE", row.HistoricalEvidence!.DataScope);
        Assert.NotNull(row.HistoricalEvidence.RecordFingerprint);
        world.History.Rows[0] = world.History.Rows[0] with { RecordId = Guid.NewGuid() };
        var detail = await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{row.RecommendationId}");
        Assert.Contains(detail!.HistoricalRecords!, record => record.RecordId == original);
        using var rejected = await manager.PostAsJsonAsync($"{Route}/{row.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Empty(world.Store.Values.OfType<AuditLog>());
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
    }

    [Fact]
    public async Task RecordPreviewLimitNeverTruncatesCountsAndDemoAdviceIsExplicit()
    {
        var world = new World(); world.History.Serious = true;
        for (var i = 0; i < 105; i++)
            world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue",
                Now.AddDays(-1 - i % 2).AddMinutes(15).AddSeconds(-i), Guid.NewGuid(), SourceKind: "RECORDED"));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new(DataScope: "RECORDED"));
        var row = Assert.Single(result.Recommendations);
        Assert.Equal(105, result.Summary!.Events.Total);
        Assert.Equal(105, row.HistoricalEvidence!.EventCount);
        Assert.Equal(100, row.HistoricalRecords!.Length);
        Assert.Equal("RECORDED", row.HistoricalEvidence.DataScope);
        Assert.All(row.HistoricalRecords, record => Assert.Equal("RECORDED", record.SourceKind));
    }

    [Theory]
    [InlineData("LEGACY", "BOTH")]
    [InlineData("ALL", "BOTH")]
    [InlineData("LIVE", "UNKNOWN")]
    public async Task AnalysisRejectsUnapprovedSourceScopes(string scope, string source)
    {
        var world = new World();
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        using var response = await manager.PostAsJsonAsync(Route + "/analyze", new HistoricalRecommendationQuery(Source: source, DataScope: scope));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, world.Model.HistoricalCalls);
    }

    [Fact]
    public void FullAnalysisQueriesTranslateStoreZoneTimeAndProvenanceWithoutUserText()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=TranslationOnly;Integrated Security=true;TrustServerCertificate=true").Options);
        var window = new AnalyticsWindow(new(2026, 11, 6), new(2026, 11, 12), "Asia/Ho_Chi_Minh", Now.AddDays(-7), Now.AddDays(1), Now, Guid.NewGuid(), []);
        var queries = new EfHistoricalRecommendationQueries(db);
        foreach (var query in new[] { queries.EventRecords(Guid.NewGuid(), window, true), queries.IncidentRecords(Guid.NewGuid(), window, true) })
        {
            var sql = query.ToQueryString();
            Assert.Contains("supermarket_id", sql);
            Assert.Contains("zone_id", sql);
            Assert.Contains("metadata_json", sql);
            Assert.DoesNotContain("description", sql);
            Assert.DoesNotContain("reported_by_user_id", sql);
            Assert.DoesNotContain("stream_uri", sql);
        }
    }

    private static async Task<HistoricalRecommendationResult> Analyze(HttpClient client, HistoricalRecommendationQuery query)
    {
        using var response = await client.PostAsJsonAsync(Route + "/analyze", query);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HistoricalRecommendationResult>())!;
    }

    private static async Task<HistoricalRecommendationResult> GenerateHistory(HttpClient client, HistoricalRecommendationQuery query)
    {
        using var response = await client.PostAsJsonAsync(Route + "/generate-historical", query);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HistoricalRecommendationResult>())!;
    }

    [Fact]
    public async Task LiveGenerationIsRetiredWithoutCallingModelOrSavingRows()
    {
        var world = new World();
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        using var response = await manager.PostAsJsonAsync(Route + "/generate", new GenerateRecommendationRequest(world.Event.EventId));
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.Contains("LIVE_RECOMMENDATION_RETIRED", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, world.Model.Calls);
        Assert.Single(world.Store.Values.OfType<Recommendation>());
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("OPERATOR", HttpStatusCode.Forbidden)]
    [InlineData("STAFF", HttpStatusCode.Forbidden)]
    [InlineData("ADMIN", HttpStatusCode.Forbidden)]
    public async Task RoutesRequireManager(string? role, HttpStatusCode expected)
    {
        var world = new World();
        await using var factory = world.Factory();
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);
        Assert.Equal(expected, (await client.GetAsync(Route)).StatusCode);
        Assert.Equal(expected, (await client.GetAsync(world.DetailPath)).StatusCode);
        Assert.Equal(expected, (await client.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("ACCEPTED"))).StatusCode);
        Assert.Equal(expected, (await client.PostAsJsonAsync(Route + "/generate", new GenerateRecommendationRequest(world.Event.EventId))).StatusCode);
        Assert.Equal(expected, (await client.PostAsJsonAsync(Route + "/analyze", new HistoricalRecommendationQuery())).StatusCode);
        Assert.Empty(world.Store.Values.OfType<AuditLog>());
    }

    [Fact]
    public async Task ReadsAreScopedAndExpiredStatusIsEffective()
    {
        var world = new World();
        world.Row.ExpiresAt = Now;
        await using var factory = world.Factory();
        using var client = ManagerClient(factory);
        using var list = await client.GetAsync($"{Route}?status=expired&zoneId={world.Row.ZoneId}&page=2&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.True(list.Headers.CacheControl?.NoStore);
        Assert.Equal(world.Row.SupermarketId, world.Queries.SupermarketId);
        Assert.Equal(new RecommendationQuery("EXPIRED", world.Row.ZoneId, 2, 1), world.Queries.Query);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Route}?pageSize=101")).StatusCode);
        var row = await client.GetFromJsonAsync<RecommendationView>(world.DetailPath);
        Assert.Equal("EXPIRED", row!.Status);
        Assert.Equal("AVAILABLE", world.Row.Status);
        world.Row.SupermarketId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(world.DetailPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("DEFERRED", "Later"))).StatusCode);
    }

    [Fact]
    public async Task DeferredThenAcceptedAuditsBothDecisionsAndLeavesOperationalRecordsAlone()
    {
        var world = new World();
        await using var factory = world.Factory();
        using var client = ManagerClient(factory);
        world.Row.Title = "Check queue";
        var zone = Assert.Single(world.Store.Values.OfType<Zone>());
        zone.Name = "Checkout";
        using var defer = await client.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("DEFERRED", " Wait for review "));
        Assert.Equal(HttpStatusCode.OK, defer.StatusCode);
        var deferred = (await defer.Content.ReadFromJsonAsync<RecommendationView>())!;
        Assert.Equal("DEFERRED", deferred.Status);
        Assert.Equal(Now, deferred.ReviewedAt);
        var deferAudit = Assert.Single(world.Store.Values.OfType<AuditLog>());
        Assert.Equal((deferred.ReviewedByUserId, Now, "Wait for review"), (deferAudit.UserId, deferAudit.CreatedAt, deferAudit.Reason));
        Assert.Equal(world.Row.RecommendationId, deferAudit.EntityId);
        zone.Name = "Changed later";
        world.Row.Title = "Updated title";
        using var snapshot = System.Text.Json.JsonDocument.Parse(deferAudit.NewValuesJson!);
        Assert.Equal("Check queue", snapshot.RootElement.GetProperty("entityName").GetString());
        Assert.Equal("Checkout", snapshot.RootElement.GetProperty("zoneName").GetString());

        using var accept = await client.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("ACCEPTED"));
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
        Assert.Equal("ACCEPTED", (await accept.Content.ReadFromJsonAsync<RecommendationView>())!.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("ACCEPTED"))).StatusCode);
        var audits = world.Store.Values.OfType<AuditLog>().ToArray();
        Assert.Equal(2, audits.Length);
        Assert.Contains("\"status\":\"DEFERRED\"", audits[1].OldValuesJson);
        Assert.Contains("\"status\":\"ACCEPTED\"", audits[1].NewValuesJson);
        Assert.Equal(2, world.Store.Values.Count - world.SeededCount);
        Assert.Equal("ACTIVE", world.Event.Status);
    }

    [Fact]
    public async Task AcceptanceRecordsDecisionWithoutPublishingOperatorWork()
    {
        var world = new World();
        var operatorRole = new Role { RoleId = Guid.NewGuid(), Name = "OPERATOR" };
        var staffRole = new Role { RoleId = Guid.NewGuid(), Name = "STAFF" };
        var first = new UserAccount { UserId = Guid.NewGuid(), RoleId = operatorRole.RoleId, Status = "ACTIVE" };
        var second = new UserAccount { UserId = Guid.NewGuid(), RoleId = operatorRole.RoleId, Status = "ACTIVE" };
        world.Store.Values.AddRange([operatorRole, staffRole, first, second,
            new UserAccount { UserId = Guid.NewGuid(), RoleId = operatorRole.RoleId, Status = "DISABLED" },
            new UserAccount { UserId = Guid.NewGuid(), RoleId = staffRole.RoleId, Status = "ACTIVE" }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("DEFERRED", "Review later"))).StatusCode);
        Assert.Empty(world.Store.Values.OfType<Notification>());
        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("ACCEPTED"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await manager.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("ACCEPTED"))).StatusCode);

        Assert.Empty(world.Store.Values.OfType<Notification>());
        Assert.Empty(world.Store.Values.OfType<NotificationRecipient>());
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
    }

    [Fact]
    public async Task OperatorCanReadOnlyAcceptedRecommendationsInConfiguredStore()
    {
        var world = new World();
        await using var factory = world.Factory();
        using var op = factory.CreateClient();
        op.DefaultRequestHeaders.Add("X-Test-Role", "OPERATOR");
        using var manager = ManagerClient(factory);
        var detailPath = $"{OperatorRoute}/{world.Row.RecommendationId}";
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(OperatorRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync(detailPath)).StatusCode);
        using var list = await op.GetAsync($"{OperatorRoute}?status=AVAILABLE&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.True(list.Headers.CacheControl?.NoStore);
        Assert.Equal(new RecommendationQuery("ACCEPTED", PageSize: 10), world.Queries.Query);
        Assert.Equal(world.Row.SupermarketId, world.Queries.SupermarketId);

        Assert.Equal(HttpStatusCode.OK, (await manager.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("ACCEPTED"))).StatusCode);
        var view = await op.GetFromJsonAsync<RecommendationView>(detailPath);
        Assert.Equal("ACCEPTED", view!.Status);
        Assert.Empty(world.Store.Values.OfType<Notification>());
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("DISMISSED", "Ignore"))).StatusCode);
        world.Row.SupermarketId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await op.GetAsync(detailPath)).StatusCode);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("changed")]
    [InlineData("cleared")]
    [InlineData("stale")]
    [InlineData("expired")]
    public async Task UnverifiableOrExpiredAcceptanceLeavesDecisionAndAuditUntouched(string change)
    {
        var world = new World();
        switch (change)
        {
            case "missing": world.Row.SupportingDataJson = null; break;
            case "malformed": world.Row.SupportingDataJson = "{\"eventEvidence\":[]}"; break;
            case "changed": world.Event.UpdatedAt = Now; break;
            case "cleared": world.Event.Status = "CLEARED"; break;
            case "stale": world.SetEvidence(Now); break;
            case "expired": world.Row.ExpiresAt = Now; break;
        }
        await using var factory = world.Factory();
        using var client = ManagerClient(factory);
        using var response = await client.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("ACCEPTED"));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(change == "expired" ? "RECOMMENDATION_EXPIRED" : "RECOMMENDATION_EVIDENCE_UNAVAILABLE", await response.Content.ReadAsStringAsync());
        Assert.Equal("AVAILABLE", world.Row.Status);
        Assert.Empty(world.Store.Values.OfType<AuditLog>());
    }

    [Fact]
    public async Task SwaggerContainsRecommendationRoutes()
    {
        var world = new World();
        await using var factory = world.Factory();
        using var client = factory.CreateClient();
        var json = await client.GetStringAsync("/swagger/v1/swagger.json");
        using var document = JsonDocument.Parse(json);
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(paths.GetProperty(Route).TryGetProperty("get", out _));
        Assert.True(paths.GetProperty(Route + "/{id}").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty(Route + "/{id}/decision").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty(Route + "/generate").TryGetProperty("post", out _));
        var historicalPost = paths.GetProperty(Route + "/generate-historical").GetProperty("post");
        Assert.Equal("#/components/schemas/HistoricalRecommendationQuery",
            historicalPost.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString());
        Assert.True(paths.GetProperty(OperatorRoute).TryGetProperty("get", out _));
        Assert.True(paths.GetProperty(OperatorRoute + "/{id}").TryGetProperty("get", out _));
        var guidance = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("RecommendationGuidance").GetProperty("properties");
        Assert.True(guidance.TryGetProperty("rationale", out _));
        Assert.True(guidance.TryGetProperty("immediateSteps", out _));
        Assert.True(guidance.TryGetProperty("recheckAfterMinutes", out _));
        Assert.True(guidance.TryGetProperty("escalationCondition", out _));
        var historical = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("HistoricalRecommendationEvidence").GetProperty("properties");
        Assert.True(historical.TryGetProperty("daysWithEvents", out _));
        Assert.True(historical.TryGetProperty("source", out _));
        Assert.True(historical.TryGetProperty("evidenceVersion", out _));
        Assert.True(document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("RecommendationView").GetProperty("properties").TryGetProperty("historicalModel", out _));
    }

    private static HttpClient ManagerClient(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "MANAGER");
        return client;
    }

    [Theory]
    [InlineData("EVENTS", 0)]
    [InlineData("EVENTS", 1)]
    [InlineData("EVENTS", 2)]
    [InlineData("EVENTS", 7)]
    [InlineData("INCIDENTS", 0)]
    [InlineData("INCIDENTS", 1)]
    [InlineData("INCIDENTS", 2)]
    [InlineData("INCIDENTS", 7)]
    public async Task SameDayRecordsAtDifferentHoursStayInTheSummaryOnly(string source, int count)
    {
        var world = new World();
        var rows = source == "EVENTS" ? world.History.Rows : world.History.Incidents;
        for (var i = 0; i < count; i++) rows.Add(new(world.Event.ZoneId, "Checkout", source == "EVENTS" ? "LONG_QUEUE" : "SPILL",
            "Problem", Now.Date.AddHours(1 + i), Guid.NewGuid(), SourceKind: source == "EVENTS" ? "LIVE" : "STAFF_REPORT"));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new(new(2026, 11, 12), new(2026, 11, 12), Source: source));
        Assert.Equal(count == 0 ? "NO_DATA" : "NO_RECURRING_PATTERN", result.Reason);
        Assert.Empty(result.Recommendations);
        Assert.Equal(0, world.Model.HistoricalCalls);
        if (count > 0)
        {
            var evidence = Assert.Single(result.Summary!.Groups).Evidence;
            Assert.Equal("MONITOR", evidence.Assessment!.Trigger);
            Assert.Equal(count, evidence.EventCount);
            Assert.Equal(1, evidence.DaysWithEvents);
            Assert.Equal("historical-pattern-v5", evidence.EvidenceVersion);
        }
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
        Assert.Empty(world.Store.Values.OfType<Notification>());
    }

    [Theory]
    [InlineData("EVENTS")]
    [InlineData("INCIDENTS")]
    public async Task DuplicateRecordIdsCannotProveIndependentEpisodes(string source)
    {
        var world = new World();
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Problem", Now.AddMinutes(-30),
            Guid.NewGuid(), SourceKind: source == "EVENTS" ? "LIVE" : "STAFF_REPORT");
        var rows = source == "EVENTS" ? world.History.Rows : world.History.Incidents;
        rows.AddRange([first, first, first with { RecordedAt = Now.AddMinutes(-5) }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new(Source: source));
        Assert.Equal("NO_RECURRING_PATTERN", result.Reason);
        Assert.Empty(result.Recommendations);
        var group = Assert.Single(result.Summary!.Groups);
        Assert.Equal(1, group.Evidence.EventCount);
        Assert.Equal(first.RecordId, Assert.Single(group.Records).RecordId);
        Assert.False(group.Recurring);
        Assert.Equal(0, world.Model.HistoricalCalls);
    }

    [Theory]
    [InlineData("EVENTS")]
    [InlineData("INCIDENTS")]
    public async Task MissingRecordIdsCannotProveIndependentEpisodes(string source)
    {
        var world = new World();
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Problem", Now.AddMinutes(-30),
            Guid.NewGuid(), SourceKind: source == "EVENTS" ? "LIVE" : "STAFF_REPORT");
        var rows = source == "EVENTS" ? world.History.Rows : world.History.Incidents;
        rows.AddRange([first, first with { RecordId = Guid.Empty }, first with { RecordId = Guid.Empty, RecordedAt = Now.AddMinutes(-5) }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new(Source: source));
        Assert.Equal("NO_RECURRING_PATTERN", result.Reason);
        Assert.Equal(1, Assert.Single(result.Summary!.Groups).Evidence.EventCount);
        Assert.Empty(result.Recommendations);
        Assert.Equal(0, world.Model.HistoricalCalls);
    }

    [Fact]
    public async Task DifferentTypesZonesAndRecordKindsNeverCombineIntoTwoEpisodes()
    {
        var world = new World();
        HistoricalRecordSample Sample(Guid zone, string type) => new(zone, "Zone", type, type, Now.AddMinutes(-30), Guid.NewGuid());
        world.History.Rows.AddRange([Sample(world.Event.ZoneId, "LONG_QUEUE"), Sample(world.Event.ZoneId, "CONGESTION"), Sample(Guid.NewGuid(), "LONG_QUEUE")]);
        world.History.Incidents.Add(Sample(world.Event.ZoneId, "LONG_QUEUE") with { SourceKind = "STAFF_REPORT" });
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        Assert.Equal("NO_RECURRING_PATTERN", result.Reason);
        Assert.Equal(4, result.Summary!.Groups.Length);
        Assert.All(result.Summary.Groups, group => { Assert.Equal(1, group.Evidence.EventCount); Assert.False(group.Recurring); });
        Assert.Equal(0, world.Model.HistoricalCalls);
    }

    [Fact]
    public async Task InvalidSourcesAndUnresolvedOrDismissedRecordsCannotMeetTheThreshold()
    {
        var world = new World();
        HistoricalRecordSample Sample(string source, bool eligible = true, string status = "CLEARED") =>
            new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Problem", Now.AddMinutes(-30), Guid.NewGuid(), status, eligible, source);
        world.History.Rows.AddRange([Sample("LIVE"), Sample("LIVE", false, "CRITICAL"), Sample("RECORDED"), Sample("UNKNOWN")]);
        world.History.Incidents.AddRange([Sample("STAFF_REPORT"), Sample("STAFF_REPORT", false, "DISMISSED")]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        Assert.Empty(result.Recommendations);
        Assert.Equal(new HistoricalSourceTotals(2, 1), result.Summary!.Events);
        Assert.Equal(new HistoricalSourceTotals(2, 1), result.Summary.Incidents);
        Assert.Equal(1, result.Summary.ExcludedRecorded);
        Assert.Equal(1, result.Summary.ExcludedUnknown);
        Assert.Equal(0, world.Model.HistoricalCalls);
    }

    [Fact]
    public async Task AOneDayBurstRanksAheadOfASmallerMultiDayGroup()
    {
        var world = new World(); world.History.Serious = true; var otherZone = Guid.NewGuid();
        for (var i = 0; i < 7; i++) world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue", Now.Date.AddHours(1 + i), Guid.NewGuid()));
        for (var i = 1; i <= 2; i++) world.History.Rows.Add(new(otherZone, "Other", "LONG_QUEUE", "Queue", Now.AddDays(-i), Guid.NewGuid()));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var result = await Analyze(manager, new());
        Assert.Equal(2, result.Recommendations.Length);
        Assert.Equal(world.Event.ZoneId, result.Summary!.Groups[0].Evidence.ZoneId);
        Assert.Equal(7, result.Summary.Groups[0].Evidence.EventCount);
        Assert.Equal(1, result.Summary.Groups[0].Evidence.DaysWithEvents);
        Assert.Null(result.Summary.Groups[0].Evidence.LocalHour);
    }

    [Theory]
    [InlineData("EVENTS")]
    [InlineData("INCIDENTS")]
    public async Task MixedHourSingleDayAdviceCanBeAcceptedWithoutOperationalSideEffects(string source)
    {
        var world = new World(); world.History.Serious = true; var rows = source == "EVENTS" ? world.History.Rows : world.History.Incidents;
        for (var i = 0; i < 2; i++) rows.Add(new(world.Event.ZoneId, "Checkout", source == "EVENTS" ? "CONGESTION" : "SPILL",
            "Problem", Now.Date.AddHours(1 + i), Guid.NewGuid(), SourceKind: source == "EVENTS" ? "LIVE" : "STAFF_REPORT"));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var item = Assert.Single((await Analyze(manager, new(Source: source))).Recommendations);
        var detail = (await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{item.RecommendationId}"))!;
        Assert.Equal(2, detail.HistoricalEvidence!.EventCount);
        Assert.Null(detail.HistoricalEvidence.LocalHour);
        using var accepted = await manager.PostAsJsonAsync($"{Route}/{item.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        accepted.EnsureSuccessStatusCode();
        Assert.Single(world.Store.Values.OfType<AuditLog>());
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
        Assert.Empty(world.Store.Values.OfType<Notification>());
    }

    [Fact]
    public async Task ArchivedHourlyEvidenceIsPreservedAndNotReusedAsCurrentAdvice()
    {
        var world = new World(); world.History.Serious = true;
        for (var i = 1; i <= 2; i++) world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue", Now.AddDays(-i), Guid.NewGuid()));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var old = Assert.Single((await Analyze(manager, new())).Recommendations);
        var saved = world.Store.Values.OfType<Recommendation>().Single(row => row.RecommendationId == old.RecommendationId);
        var data = System.Text.Json.Nodes.JsonNode.Parse(saved.SupportingDataJson!)!;
        data["historicalEvidence"]!.AsObject().Remove("assessment");
        data["historicalEvidence"]!.AsObject().Remove("ruleVersion");
        data["historicalEvidence"]!["evidenceVersion"] = "historical-pattern-v2";
        data["adviceVersion"] = "manager-prevention-v3";
        saved.SupportingDataJson = data.ToJsonString();
        world.History.Rows.Add(new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue", Now.AddDays(-1).AddHours(-1), Guid.NewGuid()));
        var current = Assert.Single((await Analyze(manager, new())).Recommendations);
        Assert.NotEqual(old.RecommendationId, current.RecommendationId);
        Assert.Equal("historical-pattern-v5", current.HistoricalEvidence!.EvidenceVersion);
        Assert.Null(current.HistoricalEvidence.LocalHour);
        var oldDetail = (await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{old.RecommendationId}"))!;
        Assert.Equal("historical-pattern-v2", oldDetail.HistoricalEvidence!.EvidenceVersion);
        Assert.Equal(2, oldDetail.HistoricalEvidence.EventCount);
        Assert.Equal(19, oldDetail.HistoricalEvidence.LocalHour);
        using var accepted = await manager.PostAsJsonAsync($"{Route}/{old.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        accepted.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("ACCEPTED", null)]
    [InlineData("DISMISSED", "No preventive change is needed")]
    public async Task HistoricalDeferredAdviceCanBeFoundReviewedAndFinalized(string decision, string? reason)
    {
        var world = new World(); world.History.Serious = true;
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var item = await HistoricalForReview(world, manager);
        var before = world.Store.Values.Count;
        var path = $"{Route}/{item.RecommendationId}";
        using var defer = await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision("DEFERRED", " Review with the team "));
        defer.EnsureSuccessStatusCode();
        var pending = (await defer.Content.ReadFromJsonAsync<RecommendationView>())!;
        Assert.Equal("DEFERRED", pending.Status);
        Assert.Equal("Review with the team", pending.DecisionReason);
        Assert.Null(pending.ExpiresAt);

        // This stub supplies the repository page; SQL status filtering has its own translation test.
        world.Queries.Items = [pending];
        var history = (await manager.GetFromJsonAsync<RecommendationPage>(Route + "?status=DEFERRED&pageSize=10"))!;
        Assert.Equal("DEFERRED", world.Queries.Query!.Status);
        Assert.Equal(item.RecommendationId, Assert.Single(history.Items).RecommendationId);
        var reopened = (await manager.GetFromJsonAsync<RecommendationView>(path))!;
        Assert.Equal(("DEFERRED", "Review with the team", pending.ReviewedByUserId),
            (reopened.Status, reopened.DecisionReason, reopened.ReviewedByUserId));

        using var finalized = await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision(decision, reason));
        finalized.EnsureSuccessStatusCode();
        var result = (await finalized.Content.ReadFromJsonAsync<RecommendationView>())!;
        Assert.Equal(decision, result.Status);
        Assert.Equal(reason, result.DecisionReason);
        var audits = world.Store.Values.OfType<AuditLog>().Where(row => row.EntityId == item.RecommendationId).ToArray();
        Assert.Equal(2, audits.Length);
        Assert.Equal("Review with the team", audits[0].Reason);
        Assert.Contains("\"status\":\"DEFERRED\"", audits[1].OldValuesJson);
        Assert.Contains($"\"status\":\"{decision}\"", audits[1].NewValuesJson);
        using var repeated = await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision("DEFERRED", "Again"));
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.Equal(2, world.Store.Values.OfType<AuditLog>().Count());
        Assert.Equal(before + 2, world.Store.Values.Count);
        Assert.Equal("ACTIVE", world.Event.Status);
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
        Assert.Empty(world.Store.Values.OfType<Notification>());
        Assert.Empty(world.Store.Values.OfType<NotificationRecipient>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task HistoricalDeferralRequiresAReasonWithoutChangingDecisionOrAudit(string? reason)
    {
        var world = new World(); world.History.Serious = true;
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var item = await HistoricalForReview(world, manager);
        using var invalid = await manager.PostAsJsonAsync($"{Route}/{item.RecommendationId}/decision", new RecommendationDecision("DEFERRED", reason));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Contains("INVALID_FIELD", await invalid.Content.ReadAsStringAsync());
        var current = (await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{item.RecommendationId}"))!;
        Assert.Equal("AVAILABLE", current.Status);
        Assert.Null(current.ReviewedAt);
        Assert.Empty(world.Store.Values.OfType<AuditLog>());
    }

    [Fact]
    public async Task DeferredHistoricalAdviceStillRevalidatesEvidenceBeforeAcceptance()
    {
        var world = new World(); world.History.Serious = true;
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var item = await HistoricalForReview(world, manager);
        var path = $"{Route}/{item.RecommendationId}";
        using var defer = await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision("DEFERRED", "Review later"));
        defer.EnsureSuccessStatusCode();
        world.History.Rows.RemoveAt(0);
        using var accept = await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision("ACCEPTED"));
        Assert.Equal(HttpStatusCode.Conflict, accept.StatusCode);
        Assert.Contains("RECOMMENDATION_EVIDENCE_UNAVAILABLE", await accept.Content.ReadAsStringAsync());
        var current = (await manager.GetFromJsonAsync<RecommendationView>(path))!;
        Assert.Equal("DEFERRED", current.Status);
        Assert.Equal("Review later", current.DecisionReason);
        Assert.Single(world.Store.Values.OfType<AuditLog>());
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
        Assert.Empty(world.Store.Values.OfType<Notification>());
    }

    private static async Task<RecommendationView> HistoricalForReview(World world, HttpClient manager)
    {
        for (var i = 1; i <= 2; i++) world.History.Rows.Add(new(world.Event.ZoneId, "Aisle", "CONGESTION", "Congestion",
            Now.AddMinutes(-i * 30), Guid.NewGuid()));
        return Assert.Single((await Analyze(manager, new())).Recommendations);
    }

    [Fact]
    public async Task StaffingRequiresDecisionAndFloorStaffAndNeverCreatesAssignments()
    {
        var world = new World();
        var zone = world.Store.Values.OfType<Zone>().Single();
        zone.ZoneType = "CHECKOUT";
        var shift = new Shift { ShiftId = Guid.NewGuid(), SupermarketId = world.Row.SupermarketId, WeekStart = new(2026, 11, 16),
            Status = "ACTIVE", StartTime = new(18, 0), EndTime = new(22, 0) };
        var cashier = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-01", Name = "Cashier" };
        var support = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-02", Name = "Floor Staff" };
        world.Store.Values.AddRange([shift, support, cashier, new CheckoutCounter { CheckoutCounterId = Guid.NewGuid(), ZoneId = zone.ZoneId, IsEnabled = true }]);
        foreach (var days in new[] { 1, 2, 3 })
            world.History.Rows.Add(new(zone.ZoneId, "Checkout", "LONG_QUEUE", "Queue", Now.AddDays(-days), Guid.NewGuid()));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var rec = Assert.Single((await GenerateHistory(manager, new(ZoneId: zone.ZoneId, DataScope: "LIVE"))).Recommendations);
        Assert.Equal(1, Assert.Single(world.Model.HistoricalSignals).Staffing?.EnabledCountersNow);
        Assert.Equal(new StaffingContext(1, 3, 0, 3), rec.Staffing);
        var path = $"{Route}/{rec.RecommendationId}";
        var request = new StaffingApproval(shift.ShiftId, shift.WeekStart, zone.ZoneId, support.SpecialtyId, 1);
        var options = await manager.GetFromJsonAsync<StaffingOption[]>(Route + "/staffing-options");
        Assert.Equal([(cashier.SpecialtyId, 1), (support.SpecialtyId, null)], options!.Select(o => (o.SpecialtyId, o.Capacity)));
        Assert.Equal(HttpStatusCode.Conflict, (await manager.PostAsJsonAsync(path + "/staffing", request)).StatusCode);
        (await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision("ACCEPTED"))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await manager.PostAsJsonAsync(path + "/staffing", request with { SpecialtyId = cashier.SpecialtyId, RequiredStaff = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await manager.PostAsJsonAsync(path + "/staffing",
            request with { WorkDates = [shift.WeekStart, shift.WeekStart.AddDays(7)] })).StatusCode);
        Assert.Empty(world.Store.Values.OfType<StaffingRequirement>());
        (await manager.PostAsJsonAsync(path + "/staffing", request with { WorkDates = [shift.WeekStart, shift.WeekStart.AddDays(2)] })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await manager.PostAsJsonAsync(path + "/staffing", request)).StatusCode);
        Assert.Equal([shift.WeekStart, shift.WeekStart.AddDays(2)], world.Store.Values.OfType<StaffingRequirement>().Select(x => x.WorkDate));
        Assert.Empty(world.Store.Values.OfType<ShiftAssignment>());
    }

    private static HistoricalRecordSample Queue(World world, int daysAgo, int? staffed) => new(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue",
        Now.AddDays(-daysAgo), Guid.NewGuid(), SourceMetadata: staffed is null ? """{"videoSourceType":"LIVE"}"""
            : $$$"""{"videoSourceType":"LIVE","openingCheckout":{"queueCount":4,"staffedCounterCount":{{{staffed}}}}}""");

    [Theory]
    [InlineData(0, "ADD_CASHIER")]
    [InlineData(1, "ADD_FLOOR_STAFF")]
    [InlineData(null, "CHECK_COUNTER")]
    public async Task CounterAttendanceDecidesTheCheckoutAction(int? staffed, string action)
    {
        var world = new World();
        foreach (var day in new[] { 1, 2, 3 }) world.History.Rows.Add(Queue(world, day, staffed));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var item = Assert.Single((await Analyze(manager, new())).Recommendations);
        Assert.Equal(action, item.Context!.Action);
        Assert.Equal(action, Assert.Single(world.Model.HistoricalSignals).Action);
        Assert.Contains(action, item.Actions!);
        Assert.Equal(staffed is null ? null : new CounterCoverage(staffed == 0 ? 3 : 0, 3), item.Context.Counter);
    }

    [Fact]
    public async Task IncidentTitleNamesTheProblemWithoutLeavingTheSystem()
    {
        var world = new World();
        foreach (var day in new[] { 1, 2, 3 })
            world.History.Incidents.Add(new(world.Event.ZoneId, "Frozen Foods", "EQUIPMENT_MALFUNCTION", "Equipment", Now.AddDays(-day), Guid.NewGuid(),
                SourceKind: "STAFF_REPORT", Title: "Freezer temperature alarm"));
        world.Model.OnDraft = signals =>
        {
            Assert.DoesNotContain("Freezer", JsonSerializer.Serialize(signals));
            throw new Supermarket.Application.ApplicationException("RECOMMENDATION_AI_UNAVAILABLE", "down", 503);
        };
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var item = Assert.Single((await Analyze(manager, new())).Recommendations);
        Assert.Equal("ARRANGE_MAINTENANCE", item.Context!.Action);
        Assert.Equal(new MainIssue("Freezer temperature alarm", 3), item.Context.MainIssue);
        Assert.Contains("Freezer temperature alarm", item.Description);
    }

    [Fact]
    public async Task DeclinedIssueStaysHiddenInEveryPeriodUntilItGetsWorse()
    {
        var world = new World();
        HistoricalRecordSample Spill(double daysAgo) => new(world.Event.ZoneId, "Aisle", "SPILL", "Spill", Now.AddDays(-daysAgo), Guid.NewGuid(), SourceKind: "STAFF_REPORT");
        foreach (var day in new[] { 1, 2, 3 }) world.History.Incidents.Add(Spill(day));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var item = Assert.Single((await Analyze(manager, new())).Recommendations);
        (await manager.PostAsJsonAsync($"{Route}/{item.RecommendationId}/decision", new RecommendationDecision("DISMISSED", "Not applicable"))).EnsureSuccessStatusCode();
        var today = DateOnly.FromDateTime(Now.AddHours(7));
        var wider = await Analyze(manager, new(today.AddDays(-29), today));
        Assert.Equal("ALL_DECLINED", wider.Reason);
        Assert.Empty(wider.Recommendations);
        Assert.Single(wider.Summary!.Groups);

        // Same rate as before is not worse; twice the weekly rate after the decision is.
        var row = world.Store.Values.OfType<Recommendation>().Single(x => x.RecommendationId == item.RecommendationId);
        row.ReviewedAt = Now.AddDays(-4);
        Assert.Equal("ALL_DECLINED", (await Analyze(manager, new())).Reason);
        foreach (var hour in new[] { .1, .2, .3, .4 }) world.History.Incidents.Add(Spill(hour));
        Assert.NotEqual(item.RecommendationId, Assert.Single((await Analyze(manager, new())).Recommendations).RecommendationId);
    }

    [Theory]
    [InlineData(1, "IMPROVED")]
    [InlineData(5, "STILL_HAPPENING")]
    public async Task AcceptedActionIsComparedAfterItsReviewDayAndFailedOnesComeBack(int after, string status)
    {
        var world = new World();
        HistoricalRecordSample Alarm(int daysAgo) => new(world.Event.ZoneId, "Frozen Foods", "EQUIPMENT_MALFUNCTION", "Equipment",
            Now.AddDays(-daysAgo), Guid.NewGuid(), SourceKind: "STAFF_REPORT");
        // Accepted eight days ago, reviewed today: seven complete days on each side.
        foreach (var day in new[] { 9, 10, 11, 12, 13 }) world.History.Incidents.Add(Alarm(day));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var today = DateOnly.FromDateTime(Now.AddHours(7));
        var item = Assert.Single((await Analyze(manager, new(today.AddDays(-20), today))).Recommendations);
        var path = $"{Route}/{item.RecommendationId}";
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await manager.PostAsJsonAsync(path + "/decision",
            new RecommendationDecision("ACCEPTED", null, "ADD_CASHIER"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await manager.PostAsJsonAsync(path + "/decision",
            new RecommendationDecision("ACCEPTED", null, "OTHER"))).StatusCode);
        var accepted = await (await manager.PostAsJsonAsync(path + "/decision",
            new RecommendationDecision("ACCEPTED", null, "ARRANGE_MAINTENANCE", 7))).Content.ReadFromJsonAsync<RecommendationView>();
        Assert.Equal(new FollowUp("ARRANGE_MAINTENANCE", today.AddDays(8), "WAITING", 0), accepted!.FollowUp);
        Assert.Equal(item.RecommendationId, Assert.Single((await Analyze(manager, new(today.AddDays(-20), today))).Recommendations).RecommendationId);

        var row = world.Store.Values.OfType<Recommendation>().Single(x => x.RecommendationId == item.RecommendationId);
        row.ReviewedAt = Now.AddDays(-8);
        row.GeneratedAt = Now.AddDays(-8);
        row.SupportingDataJson = row.SupportingDataJson!.Replace(today.AddDays(8).ToString("yyyy-MM-dd"), today.ToString("yyyy-MM-dd"));
        for (var day = 1; day <= after; day++) world.History.Incidents.Add(Alarm(day));
        var detail = await manager.GetFromJsonAsync<RecommendationView>(path);
        Assert.Equal(new FollowUp("ARRANGE_MAINTENANCE", today, status, 7, 5, after), detail!.FollowUp);

        var next = Assert.Single((await Analyze(manager, new(today.AddDays(-20), today))).Recommendations);
        Assert.Equal(status == "IMPROVED", next.RecommendationId == item.RecommendationId);
        if (status == "STILL_HAPPENING") Assert.Equal(detail.FollowUp, next.Context!.Previous);
        Assert.DoesNotContain(world.Store.Values, value => value is WorkTask or ShiftAssignment);
    }

    [Fact]
    public async Task FewerEventsWithoutCameraDataIsNotAnImprovement()
    {
        var world = new World();
        foreach (var day in new[] { 9, 10, 11 }) world.History.Rows.Add(Queue(world, day, 1));
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var today = DateOnly.FromDateTime(Now.AddHours(7));
        var item = Assert.Single((await Analyze(manager, new(today.AddDays(-20), today))).Recommendations);
        var path = $"{Route}/{item.RecommendationId}";
        (await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision("ACCEPTED", null, "CHECK_COUNTER", 7))).EnsureSuccessStatusCode();
        var row = world.Store.Values.OfType<Recommendation>().Single(x => x.RecommendationId == item.RecommendationId);
        row.ReviewedAt = Now.AddDays(-8);
        row.SupportingDataJson = row.SupportingDataJson!.Replace(today.AddDays(8).ToString("yyyy-MM-dd"), today.ToString("yyyy-MM-dd"));
        Assert.Equal("INSUFFICIENT", (await manager.GetFromJsonAsync<RecommendationView>(path))!.FollowUp!.Status);
        world.History.Samples = Enumerable.Range(1, 15).Where(day => day != 8).Select(day => new TrafficSample(world.Event.ZoneId, "Checkout",
            Now.AddDays(-day), 300, 300, 300, Guid.NewGuid(), "c")).ToArray();
        Assert.Equal(new FollowUp("CHECK_COUNTER", today, "IMPROVED", 7, 3, 0), (await manager.GetFromJsonAsync<RecommendationView>(path))!.FollowUp);
    }

    [Fact]
    public async Task SameIssueRefreshesOpenEvidenceButPreservesAcceptedSnapshot()
    {
        var world = new World(); world.History.Serious = true;
        var sample = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Queue", Now.AddDays(-1), Guid.NewGuid());
        world.History.Rows.AddRange([sample, sample with { RecordedAt = Now.AddDays(-2), RecordId = Guid.NewGuid() }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var original = Assert.Single((await Analyze(manager, new())).Recommendations);
        world.History.Rows.Add(sample with { RecordedAt = Now.AddDays(-3), RecordId = Guid.NewGuid() });
        var updated = Assert.Single((await Analyze(manager, new(ZoneId: world.Event.ZoneId))).Recommendations);
        Assert.Equal(original.RecommendationId, updated.RecommendationId);
        var path = $"{Route}/{updated.RecommendationId}";
        Assert.Equal(3, (await manager.GetFromJsonAsync<RecommendationView>(path))!.HistoricalEvidence!.EventCount);
        (await manager.PostAsJsonAsync(path + "/decision", new RecommendationDecision("ACCEPTED"))).EnsureSuccessStatusCode();
        world.History.Rows.Add(sample with { RecordedAt = Now.AddDays(-4), RecordId = Guid.NewGuid() });
        var accepted = Assert.Single((await Analyze(manager, new())).Recommendations);
        Assert.Equal(original.RecommendationId, accepted.RecommendationId);
        Assert.Equal(4, accepted.HistoricalEvidence!.EventCount);
        Assert.Equal(3, (await manager.GetFromJsonAsync<RecommendationView>(path))!.HistoricalEvidence!.EventCount);
        Assert.Equal(1, world.Model.HistoricalCalls);

        world.History.Rows.Clear();
        foreach (var d in new[] { 1, 2 })
            world.History.Rows.Add(sample with { RecordedAt = Now.AddDays(-d).AddHours(-2), RecordId = Guid.NewGuid() });
        Assert.NotEqual(original.RecommendationId, Assert.Single((await Analyze(manager, new())).Recommendations).RecommendationId);
        Assert.Equal(2, world.Model.HistoricalCalls);
    }

    [Fact]
    public async Task PublishedPlanWinsOverNewerAcceptedDuplicateUntilRecurrence()
    {
        var world = new World();
        var zone = world.Event.ZoneId;
        var first = new HistoricalRecordSample(zone, "Checkout", "LONG_QUEUE", "Queue", Now.AddDays(-4), Guid.NewGuid());
        world.History.Rows.AddRange([first, first with { RecordedAt = Now.AddDays(-5), RecordId = Guid.NewGuid() },
            first with { RecordedAt = Now.AddDays(-6), RecordId = Guid.NewGuid() }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        var original = Assert.Single((await Analyze(manager, new())).Recommendations);
        var saved = world.Store.Values.OfType<Recommendation>().Single(x => x.RecommendationId == original.RecommendationId);
        saved.GeneratedAt = Now.AddDays(-3);
        saved.Status = RecommendationStatus.Accepted;
        var duplicate = new Recommendation { RecommendationId = Guid.NewGuid(), SupermarketId = saved.SupermarketId,
            ZoneId = zone, Status = RecommendationStatus.Accepted, RecommendationType = saved.RecommendationType,
            SupportingDataJson = saved.SupportingDataJson, GeneratedAt = saved.GeneratedAt.AddHours(1) };
        var shift = new Shift { ShiftId = Guid.NewGuid(), SupermarketId = saved.SupermarketId, StartTime = new(18, 0), EndTime = new(22, 0) };
        var role = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-02", Name = "Floor Staff" };
        var target = new StaffingRequirement { StaffingRequirementId = Guid.NewGuid(), RecommendationId = saved.RecommendationId,
            WorkDate = new(2026, 11, 16), ZoneId = zone, ShiftId = shift.ShiftId, SpecialtyId = role.SpecialtyId, RequiredStaff = 1 };
        var worker = new UserAccount { UserId = Guid.NewGuid(), SpecialtyId = role.SpecialtyId };
        var assignment = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), WorkDate = target.WorkDate,
            ShiftId = shift.ShiftId, UserId = worker.UserId, Status = "SCHEDULED" };
        world.Store.Values.AddRange([duplicate, shift, target, role, worker, assignment,
            new StaffZoneAssignment { ShiftAssignmentId = assignment.ShiftAssignmentId, ZoneId = zone, AssignedAt = Now.AddDays(-6) }]);
        var plan = Assert.Single((await Analyze(manager, new())).Recommendations);
        Assert.Equal(saved.RecommendationId, plan.RecommendationId);
        Assert.Equal("SCHEDULED", plan.ActivePlan!.Status);
        var detail = await manager.GetFromJsonAsync<RecommendationView>($"{Route}/{duplicate.RecommendationId}");
        Assert.Equal(plan.ActivePlan, detail!.ActivePlan);
        target.WorkDate = assignment.WorkDate = new(2026, 11, 12);
        Assert.Equal("MONITORING", Assert.Single((await Analyze(manager, new())).Recommendations).ActivePlan!.Status);
        target.WorkDate = assignment.WorkDate = new(2026, 11, 10);
        var completed = Assert.Single((await Analyze(manager, new())).Recommendations);
        Assert.Equal(saved.RecommendationId, completed.RecommendationId);
        Assert.Equal("INSUFFICIENT", Assert.Single(completed.Impacts!).Status);
        var path = $"{Route}/{saved.RecommendationId}";
        var closed = await manager.GetFromJsonAsync<RecommendationView>(path);
        Assert.Null(closed!.ActivePlan);
        Assert.Equal(completed.Impacts, closed.Impacts);
        var retry = await manager.PostAsJsonAsync(path + "/staffing",
            new StaffingApproval(shift.ShiftId, new(2026, 11, 16), zone, role.SpecialtyId, 1));
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Contains("STAFFING_DUPLICATE", await retry.Content.ReadAsStringAsync());
        Assert.Single(world.Store.Values.OfType<StaffingRequirement>());
        Assert.Equal(1, world.Model.HistoricalCalls);
        world.History.Rows.Add(first with { RecordedAt = Now.AddDays(-1), RecordId = Guid.NewGuid() });
        var next = Assert.Single((await Analyze(manager, new())).Recommendations);
        Assert.NotEqual(saved.RecommendationId, next.RecommendationId);
        Assert.Equal(2, world.Model.HistoricalCalls);
    }

    private sealed class World
    {
        public readonly MonitoringSetupTests.MemoryStore Store = new();
        public readonly QueriesStub Queries = new();
        public readonly HistoricalQueriesStub History = new();
        public readonly ModelStub Model = new();
        public readonly Recommendation Row;
        public readonly OperationalEvent Event;
        public readonly int SeededCount;
        public string DetailPath => $"{Route}/{Row.RecommendationId}";
        public string DecisionPath => $"{DetailPath}/decision";

        public World()
        {
            var market = new Domain.Supermarket { SupermarketId = Guid.NewGuid() };
            var floor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = market.SupermarketId };
            var zone = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId };
            Event = new() { EventId = Guid.NewGuid(), ZoneId = zone.ZoneId, Status = "ACTIVE", LastObservedAt = Now.AddSeconds(-2), UpdatedAt = Now.AddSeconds(-2) };
            Row = new() { RecommendationId = Guid.NewGuid(), SupermarketId = market.SupermarketId, ZoneId = zone.ZoneId,
                EventId = Event.EventId, GeneratedAt = Now.AddSeconds(-1), ExpiresAt = Now.AddMinutes(1) };
            SetEvidence(Now.AddSeconds(5));
            Store.Values.AddRange([market, floor, zone, Event, Row]);
            SeededCount = Store.Values.Count;
        }

        public void SetEvidence(DateTime validUntil) => Row.SupportingDataJson = JsonSerializer.Serialize(new
        {
            EventEvidence = new RecommendationEventEvidence(Event.EventId, Event.LastObservedAt, Event.UpdatedAt, validUntil)
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory() => new SetupOverviewTests.Factory(Store)
            .WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Swagger:Enabled"] = "true",
                    ["Store:TimeZone"] = "Asia/Ho_Chi_Minh"
                }))
                .ConfigureTestServices(services =>
                {
                    services.RemoveAll<IClock>();
                    services.AddSingleton<IClock>(new StaffTaskTests.Clock { UtcNow = Now });
                    services.RemoveAll<IRecommendationQueries>();
                    services.AddSingleton<IRecommendationQueries>(Queries);
                    services.RemoveAll<IAnalyticsQueries>();
                    services.RemoveAll<IHistoricalRecommendationQueries>();
                    services.AddSingleton<IHistoricalRecommendationQueries>(History);
                    services.RemoveAll<IRecommendationModel>();
                    services.AddSingleton<IRecommendationModel>(Model);
                }));
    }

    private sealed class HistoricalQueriesStub : IHistoricalRecommendationQueries
    {
        public List<HistoricalRecordSample> Rows { get; } = [];
        public List<HistoricalRecordSample> Incidents { get; } = [];
        /// <summary>Makes every record critical, for tests about what happens after a group qualifies.</summary>
        public bool Serious;
        public TrafficSample[] Samples = [];
        public Task<IReadOnlyList<TrafficSample>> Traffic(Guid zone, AnalyticsWindow window, CancellationToken ct) => Task.FromResult<IReadOnlyList<TrafficSample>>(Samples);

        public IAsyncEnumerable<HistoricalRecordSample> ClearedEvents(Guid supermarketId, AnalyticsWindow window) => Filter(Rows, window);
        public IAsyncEnumerable<HistoricalRecordSample> RecordedIncidents(Guid supermarketId, AnalyticsWindow window) => Filter(Incidents, window);

        private async IAsyncEnumerable<HistoricalRecordSample> Filter(List<HistoricalRecordSample> rows, AnalyticsWindow window)
        {
            await Task.Yield();
            foreach (var row in rows.Where(row => row.RecordedAt >= window.FromUtc && row.RecordedAt < window.ToUtcExclusive
                && (window.ZoneId == null || row.ZoneId == window.ZoneId)))
                yield return Serious ? row with { Priority = "CRITICAL", IncidentSla = """{"priorityCode":"CRITICAL"}""" } : row;
        }
    }

    private sealed class ModelStub : IRecommendationModel
    {
        public int Calls;
        public int HistoricalCalls;
        public HistoricalRecommendationSignal[] HistoricalSignals = [];
        public Func<RecommendationChoice> OnChoose = () => throw new InvalidOperationException();
        public Func<IReadOnlyList<HistoricalRecommendationSignal>, HistoricalRecommendationDrafts> OnDraft = signals =>
            new("test-historical-model", signals.Select(signal => new HistoricalRecommendationDraft(signal.CandidateIndex,
                $"Model advice for {signal.RecordType}", "Review the recurring condition with the team.")).ToArray());

        public Task<RecommendationChoice> Choose(RecommendationSignal signal, IReadOnlyList<string> actions, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(OnChoose());
        }

        public Task<HistoricalRecommendationDrafts> DraftHistorical(IReadOnlyList<HistoricalRecommendationSignal> signals, CancellationToken ct)
        {
            HistoricalCalls++;
            HistoricalSignals = signals.ToArray();
            return Task.FromResult(OnDraft(signals));
        }
    }

    private sealed class QueriesStub : IRecommendationQueries
    {
        public RecommendationQuery? Query;
        public Guid SupermarketId;
        public RecommendationView[] Items = [];
        public Task<RecommendationPage> List(Guid supermarketId, RecommendationQuery query, DateTime now, bool forOperator, CancellationToken ct)
        {
            SupermarketId = supermarketId;
            Query = query;
            return Task.FromResult(new RecommendationPage(Items, query.Page, query.PageSize, false));
        }
    }
}
