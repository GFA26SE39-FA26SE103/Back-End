using System.Net;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

/// <summary>Exact boundary and isolated-service fixtures for the Report 5 unit matrices.</summary>
public sealed class Report5UnitCoverageTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 2, 30, 0, DateTimeKind.Utc);
    private static Point[] Triangle => [new(0, 0), new(1, 0), new(0, 1)];

    [Theory]
    [InlineData("UT-FE03-001", 2, 5000, null)]
    [InlineData("UT-FE03-002", 3, 4000, null)]
    [InlineData("UT-FE03-003", 3, 5000, "WARNING")]
    [InlineData("UT-FE03-004", 5, 5000, "CRITICAL")]
    public void QueueThresholdMatrix(string caseId, int people, int elapsedMs, string? expected)
    {
        Assert.StartsWith("UT-FE03-", caseId);
        var settings = new MonitoringEvaluationSettings("QUEUE_LENGTH", "PEOPLE", 3, 5, 5, 10, true, ClearDurationSec: 5);
        var session = Guid.NewGuid(); var epoch = Guid.NewGuid();
        RuleObservation At(long seq, long time) => new(session, epoch, seq, time, people, "fixture", false);
        var initial = MonitoringRuleEvaluator.Evaluate(settings, new(), At(1, 0));
        var result = MonitoringRuleEvaluator.Evaluate(settings, initial.NextState, At(2, elapsedMs));
        Assert.Equal(expected, result.EligibleSeverity);
    }

    [Fact]
    public void QueueRecoveryNeedsFiveSecondsOfValidLowMeasurements()
    {
        var settings = new MonitoringEvaluationSettings("QUEUE_LENGTH", "PEOPLE", 3, 5, 0, 10, true, ClearDurationSec: 5);
        var session = Guid.NewGuid(); var epoch = Guid.NewGuid();
        RuleObservation At(long seq, long time, int people, bool gap = false) => new(session, epoch, seq, time, people, "fixture", gap);
        var critical = MonitoringRuleEvaluator.Evaluate(settings, new(), At(1, 0, 5));
        var firstHealthy = MonitoringRuleEvaluator.Evaluate(settings, critical.NextState, At(2, 6000, 2));
        Assert.False(firstHealthy.ShouldClear);
        var almost = MonitoringRuleEvaluator.Evaluate(settings, firstHealthy.NextState, At(3, 10999, 2));
        Assert.False(almost.ShouldClear);
        var recovered = MonitoringRuleEvaluator.Evaluate(settings, almost.NextState, At(4, 11000, 2));
        Assert.True(recovered.ShouldClear);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(209, true)]
    [InlineData(210, true)]
    [InlineData(211, false)]
    public void PlannedStartBoundaryMatrix(int minutesAfterAcceptance, bool valid)
    {
        var planned = Now.AddMinutes(minutesAfterAcceptance);
        if (valid) TaskRules.PlannedStart(planned, Now, Now.AddMinutes(210));
        else Assert.Equal("INVALID_PLANNED_START", Assert.Throws<DomainException>(() =>
            TaskRules.PlannedStart(planned, Now, Now.AddMinutes(210))).Code);
    }

    [Theory]
    [InlineData(12, 0, true)]
    [InlineData(12, 59, true)]
    [InlineData(13, 0, false)]
    public void ShiftOverlapBoundaryMatrix(int startHour, int startMinute, bool overlaps)
        => Assert.Equal(overlaps, ShiftRules.Overlaps(new(9, 0), new(13, 0), new(startHour, startMinute), new(17, 0)));

    [Theory]
    [InlineData("UT-FE02-001")]
    [InlineData("UT-FE02-002")]
    [InlineData("UT-FE02-003")]
    [InlineData("UT-FE02-004")]
    [InlineData("UT-FE02-005")]
    [InlineData("UT-FE02-006")]
    public async Task CameraZoneMappingMatrix(string caseId)
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var camera = new Camera { CameraId = Guid.NewGuid(), FloorId = Guid.NewGuid() };
        var zone = new Zone { ZoneId = Guid.NewGuid(), FloorId = camera.FloorId };
        store.Values.AddRange([camera, zone]);
        var setup = new CameraSetup(store, new MonitoringSetupTests.User("ADMIN"), null!, null!, new StaffTaskTests.Clock { UtcNow = Now });
        if (caseId == "UT-FE02-002")
        {
            var error = await Assert.ThrowsAsync<AppError>(() => setup.Map(Guid.NewGuid(), zone.ZoneId, new(Triangle), default));
            Assert.Equal("NOT_FOUND", error.Code); Assert.Empty(store.Values.OfType<CameraZoneMapping>()); return;
        }
        if (caseId == "UT-FE02-003")
        {
            zone.FloorId = Guid.NewGuid();
            await Assert.ThrowsAsync<DomainException>(() => setup.Map(camera.CameraId, zone.ZoneId, new(Triangle), default));
            Assert.Empty(store.Values.OfType<CameraZoneMapping>()); return;
        }
        var first = await setup.Map(camera.CameraId, zone.ZoneId, new(Triangle), default);
        if (caseId == "UT-FE02-004")
        {
            var repeated = await setup.Map(camera.CameraId, zone.ZoneId, new(Triangle), default);
            Assert.Equal((first.CameraZoneId, first.CameraId, first.ZoneId, first.Status),
                (repeated.CameraZoneId, repeated.CameraId, repeated.ZoneId, repeated.Status));
            Assert.Equal(first.RoiPolygon, repeated.RoiPolygon); Assert.Single(store.Values.OfType<CameraZoneMapping>());
        }
        else if (caseId is "UT-FE02-005" or "UT-FE02-006")
        {
            var second = new Camera { CameraId = Guid.NewGuid(), FloorId = camera.FloorId }; store.Values.Add(second);
            await setup.Map(second.CameraId, zone.ZoneId, new(Triangle), default);
            Assert.Equal(2, store.Values.OfType<CameraZoneMapping>().Count());
        }
        else Assert.Single(store.Values.OfType<CameraZoneMapping>());
    }

    [Fact]
    public async Task DisabledAccountCannotSignInOrReceiveAToken()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        store.Values.Add(new UserAccount { UserId = Guid.NewGuid(), Email = "disabled@test.local", Status = "DISABLED", PasswordHash = "valid-hash" });
        var tokens = new Tokens();
        var accounts = new Accounts(store, new MonitoringSetupTests.User("STAFF"), new Passwords(), tokens);
        var error = await Assert.ThrowsAsync<AppError>(() => accounts.Login(new("disabled@test.local", "correct-password"), default));
        Assert.Equal((401, "INVALID_CREDENTIALS"), (error.Status, error.Code)); Assert.Equal(0, tokens.Calls);
    }

    [Fact]
    public async Task AnonymousClientCannotReadProtectedUsers()
    {
        await using var factory = new SetupOverviewTests.Factory(new MonitoringSetupTests.MemoryStore());
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/users")).StatusCode);
    }

    [Fact]
    public async Task StaffCannotMutateCameraMappings()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var setup = new CameraSetup(store, new MonitoringSetupTests.User("STAFF"), null!, null!, new StaffTaskTests.Clock { UtcNow = Now });
        var error = await Assert.ThrowsAsync<AppError>(() => setup.Map(Guid.NewGuid(), Guid.NewGuid(), new(Triangle), default));
        Assert.Equal((403, "FORBIDDEN"), (error.Status, error.Code)); Assert.Empty(store.Values);
    }

    [Fact]
    public void OperationalRuleRejectsTheLegacyIncidentTarget()
    {
        var type = new OperationalEventType { EventTypeId = Guid.NewGuid(), Code = "LONG_QUEUE", MeasurementType = "QUEUE_LENGTH" };
        var rule = new MonitoringRule { OutcomeType = "INCIDENT", EventTypeId = null, WarningThreshold = 3, CriticalThreshold = 5, ThresholdUnit = "PEOPLE" };
        Assert.Equal("INVALID_RULE_TARGET", Assert.Throws<DomainException>(() => MonitoringPolicy.Validate(rule, type)).Code);
    }

    /// <summary>Report 5 IT-FE12-014: a failed sign-in is audited with action, actor and time, and never with the password.</summary>
    [Fact]
    public async Task FailedSignInIsAuditedWithoutThePassword()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var userId = Guid.NewGuid();
        store.Values.Add(new UserAccount { UserId = userId, Email = "staff@test.local", Status = "ACTIVE", PasswordHash = "valid-hash" });
        var accounts = new Accounts(store, new MonitoringSetupTests.User("STAFF"), new Passwords(), new Tokens());

        var wrong = await Assert.ThrowsAsync<AppError>(() => accounts.Login(new("Staff@Test.local", "Wrong-Password-123!"), default));
        var unknown = await Assert.ThrowsAsync<AppError>(() => accounts.Login(new("nobody@test.local", "Other-Secret-456!"), default));

        Assert.Equal("INVALID_CREDENTIALS", wrong.Code);
        Assert.Equal("INVALID_CREDENTIALS", unknown.Code);
        var audits = store.Values.OfType<AuditLog>().ToList();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => { Assert.Equal("LOGIN_FAILED", a.Action); Assert.Equal("FAILED", a.ResultStatus); Assert.NotEqual(default, a.CreatedAt); });
        Assert.Equal(userId, audits[0].UserId);
        Assert.Null(audits[1].UserId);
        var all = string.Join("|", audits.Select(a => a.NewValuesJson + a.OldValuesJson + a.Reason));
        Assert.DoesNotContain("Wrong-Password-123!", all);
        Assert.DoesNotContain("Other-Secret-456!", all);
        Assert.DoesNotContain("valid-hash", all);
    }

    private sealed class Passwords : IPasswordService
    {
        public string Hash(string password) => "valid-hash";
        public bool Verify(string hash, string password) => hash == "valid-hash" && password == "correct-password";
    }
    private sealed class Tokens : ITokenIssuer
    {
        public int Calls { get; private set; }
        public LoginResponse Issue(UserView user, string passwordHash) { Calls++; throw new InvalidOperationException("A disabled account must never get a token."); }
    }
}
