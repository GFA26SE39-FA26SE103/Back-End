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
        var world = new World();
        world.Event.Status = "CLEARED";
        var zoneId = world.Event.ZoneId;
        var operatorRole = new Role { RoleId = Guid.NewGuid(), Name = "OPERATOR" };
        var operatorUser = new UserAccount { UserId = Guid.NewGuid(), RoleId = operatorRole.RoleId, Status = "ACTIVE" };
        world.Store.Values.AddRange([operatorRole, operatorUser]);
        foreach (var type in HistoricalRecommendationReader.SupportedEventTypes)
        {
            world.History.Rows.Add(new(zoneId, "Checkout A", type, type, Now.AddDays(-2)));
            world.History.Rows.Add(new(zoneId, "Checkout A", type, type, Now.AddDays(-1)));
        }
        world.History.Rows.Add(new(zoneId, "Checkout A", "LONG_QUEUE", "LONG_QUEUE", Now.AddDays(-1).AddMinutes(15)));
        world.History.Rows.Add(new(Guid.NewGuid(), "Other zone", "LONG_QUEUE", "LONG_QUEUE", Now.AddDays(-1)));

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
    public async Task HistoryRequiresRecurrenceAcrossDatesAndRevalidatesItBeforeAcceptance()
    {
        var world = new World();
        world.Event.Status = "CLEARED";
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1));
        world.History.Rows.AddRange([first, first with { RecordedAt = first.RecordedAt.AddMinutes(10) }]);
        await using var factory = world.Factory();
        using var manager = ManagerClient(factory);
        Assert.Equal("PERIOD_TOO_SHORT", (await GenerateHistory(manager, new(new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 12)))).Reason);
        Assert.Equal("NO_RECURRING_PATTERN", (await GenerateHistory(manager, new())).Reason);
        world.History.Rows.Add(first with { RecordedAt = Now.AddDays(-2) });
        var row = Assert.Single((await GenerateHistory(manager, new())).Recommendations);

        world.History.Rows.RemoveAt(2);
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
        var world = new World();
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1));
        world.History.Rows.AddRange([first, first with { RecordedAt = Now.AddDays(-2) }]);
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
        world.History.Rows.RemoveAt(1);
        using var stale = await manager.PostAsJsonAsync($"{Route}/{saved.RecommendationId}/decision", new RecommendationDecision("ACCEPTED"));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("RECOMMENDATION_EVIDENCE_UNAVAILABLE", await stale.Content.ReadAsStringAsync());
        world.History.Rows.Add(first with { RecordedAt = Now.AddDays(-2) });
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
        var world = new World();
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1));
        world.History.Rows.AddRange([first, first with { RecordedAt = Now.AddDays(-2) }]);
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
        var world = new World();
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1));
        world.History.Rows.AddRange([first, first with { RecordedAt = Now.AddDays(-2) }]);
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
        var world = new World();
        var first = new HistoricalRecordSample(world.Event.ZoneId, "Checkout", "LONG_QUEUE", "Long queue", Now.AddDays(-1));
        world.History.Rows.AddRange([first, first with { RecordedAt = Now.AddDays(-2) }]);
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
        var world = new World();
        var zoneId = world.Event.ZoneId;
        var first = new HistoricalRecordSample(zoneId, "Aisle A", "SPILL", "Spill", Now.AddDays(-2));
        world.History.Incidents.AddRange([first, first with { RecordedAt = Now.AddDays(-1).AddHours(2) },
            first with { ZoneId = Guid.NewGuid() }]);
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
        using var defer = await client.PostAsJsonAsync(world.DecisionPath, new RecommendationDecision("DEFERRED", " Wait for review "));
        Assert.Equal(HttpStatusCode.OK, defer.StatusCode);
        var deferred = (await defer.Content.ReadFromJsonAsync<RecommendationView>())!;
        Assert.Equal("DEFERRED", deferred.Status);
        Assert.Equal(Now, deferred.ReviewedAt);
        var deferAudit = Assert.Single(world.Store.Values.OfType<AuditLog>());
        Assert.Equal((deferred.ReviewedByUserId, Now, "Wait for review"), (deferAudit.UserId, deferAudit.CreatedAt, deferAudit.Reason));
        Assert.Equal(world.Row.RecommendationId, deferAudit.EntityId);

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

        public IAsyncEnumerable<HistoricalRecordSample> ClearedEvents(Guid supermarketId, AnalyticsWindow window) => Filter(Rows, window);
        public IAsyncEnumerable<HistoricalRecordSample> RecordedIncidents(Guid supermarketId, AnalyticsWindow window) => Filter(Incidents, window);

        private static async IAsyncEnumerable<HistoricalRecordSample> Filter(List<HistoricalRecordSample> rows, AnalyticsWindow window)
        {
            await Task.Yield();
            foreach (var row in rows.Where(row => row.RecordedAt >= window.FromUtc && row.RecordedAt < window.ToUtcExclusive
                && (window.ZoneId == null || row.ZoneId == window.ZoneId)))
                yield return row;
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
        public Task<RecommendationPage> List(Guid supermarketId, RecommendationQuery query, DateTime now, bool forOperator, CancellationToken ct)
        {
            SupermarketId = supermarketId;
            Query = query;
            return Task.FromResult(new RecommendationPage([], query.Page, query.PageSize, false));
        }
    }
}
