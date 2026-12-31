using System.Text.Json;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

public sealed class HazardMonitoringConfigurationTests
{
    [Theory]
    [InlineData("SPILL_BROKEN_EQUIPMENT", "Spill", null)]
    [InlineData("PATHWAY_OBSTRUCTION", "Pathway Obstruction", null)]
    [InlineData("SPILL_BROKEN_EQUIPMENT", "Spill", "sla")]
    [InlineData("PATHWAY_OBSTRUCTION", "Pathway Obstruction", "sla")]
    [InlineData("SPILL_BROKEN_EQUIPMENT", "Spill", "mapping")]
    [InlineData("PATHWAY_OBSTRUCTION", "Pathway Obstruction", "mapping")]
    public async Task HazardDisplayOverviewResolvesIncidentCatalogWithoutClaimingDispatchReadiness(string code, string name, string? missing)
    {
        var h = new MonitoringSetupTests.Harness();
        var type = AddType(h, code); type.Name = name;
        await h.Setup.Save(h.Zone.ZoneId, new MonitoringRequest("Hazard", Rules: [Request(type.IncidentTypeId)],
            ExpectedUpdatedAt: h.Configuration.UpdatedAt), default);
        if (missing == "sla") h.Store.Values.RemoveAll(value => value is SlaPolicy);
        if (missing == "mapping") h.Store.Values.RemoveAll(value => value is IncidentTypeTaskType);
        var supermarket = new Supermarket.Domain.Supermarket { SupermarketId = Guid.NewGuid(), Name = "Test store" };
        h.Store.Values.AddRange([supermarket, new Floor { FloorId = h.Zone.FloorId, SupermarketId = supermarket.SupermarketId }]);
        var overview = await new SetupOverview(h.Store, new MonitoringSetupTests.User("ADMIN"), new DisplayClock(), new CameraHealthRuntimeState()).Get(default);
        var zone = Assert.Single(Assert.Single(overview.Floors).Zones);
        Assert.DoesNotContain(zone.Issues, issue => issue.Code == "INCIDENT_TYPE_MISSING");
        Assert.False(zone.SetupReady);
        Assert.False(zone.CanActivate);
        Assert.Equal(0, overview.Totals.ReadyToActivateCount);
        Assert.Contains(zone.Warnings, warning => warning.Contains("incident SLA", StringComparison.Ordinal));
        Assert.Equal(missing is null, (await h.Setup.Review(h.Zone.ZoneId, default)).CanActivate);
        if (missing is null)
        {
            h.Configuration.Status = "ACTIVE";
            var active = await new SetupOverview(h.Store, new MonitoringSetupTests.User("ADMIN"), new DisplayClock(), new CameraHealthRuntimeState()).Get(default);
            var activeZone = Assert.Single(Assert.Single(active.Floors).Zones);
            Assert.True(activeZone.SetupReady);
            Assert.False(activeZone.CanActivate);
            Assert.DoesNotContain(activeZone.Warnings, warning => warning.Contains("incident SLA", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("SPILL_BROKEN_EQUIPMENT", "Spill")]
    [InlineData("PATHWAY_OBSTRUCTION", "Pathway Obstruction")]
    public async Task HazardDisplayZoneUsageResolvesIncidentNameAndPreservesRuleId(string code, string name)
    {
        var h = new MonitoringSetupTests.Harness();
        var type = AddType(h, code); type.Name = name;
        var saved = await h.Setup.Save(h.Zone.ZoneId, new MonitoringRequest("Hazard", Rules: [Request(type.IncidentTypeId)],
            ExpectedUpdatedAt: h.Configuration.UpdatedAt), default);
        var usage = await new StoreSetup(h.Store, new MonitoringSetupTests.User("ADMIN")).ZoneUsage(h.Zone.ZoneId, default);
        var rule = Assert.Single(Assert.IsType<ZoneMonitoringUsageView>(usage.Monitoring).Rules);
        Assert.Equal(name, rule.Name);
        Assert.Equal(Assert.Single(saved.Rules).RuleId, rule.RuleId);
        Assert.True(rule.Enabled);
    }

    private sealed class DisplayClock : IClock { public DateTime UtcNow => DateTime.UnixEpoch; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigurationReadsRefuseAnIncompatibleSchema(bool review)
    {
        var h = new MonitoringSetupTests.Harness();
        var setup = new MonitoringSetup(h.Store, new MonitoringSetupTests.User("ADMIN"), new UnreadySchema());
        var error = review
            ? await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() => setup.Review(h.Zone.ZoneId, default))
            : await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() => setup.Get(h.Zone.ZoneId, default));
        Assert.Equal("MONITORING_SCHEMA_NOT_READY", error.Code);
    }

    [Fact]
    public async Task RuntimeSnapshotRefusesAnIncompatibleSchemaBeforeReadingRules()
    {
        var h = new MonitoringSetupTests.Harness();
        var reader = new MonitoringSnapshotReader(h.Store, runtimeQueries: new UnreadySchema());
        var error = await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() => reader.ReadAll(default));
        Assert.Equal("MONITORING_SCHEMA_NOT_READY", error.Code);
    }

    [Theory]
    [InlineData("SPILL_BROKEN_EQUIPMENT", "SPILL")]
    [InlineData("PATHWAY_OBSTRUCTION", "OBSTRUCTION")]
    public async Task HazardOnlySetupUsesExistingConfigurationAndRoi(string code, string mode)
    {
        var h = new MonitoringSetupTests.Harness();
        var type = AddType(h, code);
        var catalog = Assert.Single(await h.Setup.IncidentTypes(default));
        Assert.Equal("STAFF_REPORTED", catalog.SourceType);
        Assert.Equal(mode, catalog.MeasurementType);
        Assert.True(catalog.Supported);
        // JSON exercises omitted eventTypeId and omitted scalar fields without depending on a new constructor.
        var request = JsonSerializer.Deserialize<MonitoringRuleRequest>(
            $$"""{"outcomeType":"INCIDENT","incidentTypeId":"{{type.IncidentTypeId}}","sustainSec":5,"clearDurationSec":1,"parametersJson":"{\"referenceVersion\":2}"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var saved = await h.Setup.Save(h.Zone.ZoneId,
            new MonitoringRequest("Hazards", .7m, [request], h.Configuration.UpdatedAt), default);
        var view = Assert.Single(saved.Rules);
        Assert.Equal(code, view.EventCode);
        Assert.Null(view.WarningThreshold);
        Assert.Null(view.CriticalThreshold);
        Assert.Null(view.ThresholdUnit);
        Assert.Equal("INCIDENT", view.OutcomeType);
        Assert.Equal(type.IncidentTypeId, view.IncidentTypeId);
        Assert.True((await h.Setup.Review(h.Zone.ZoneId, default)).CanActivate);
        await h.Setup.Activate(h.Zone.ZoneId, true, saved.UpdatedAt, default);
        var camera = Assert.Single(await new MonitoringSnapshotReader(h.Store).ReadAll(default));
        Assert.Null(camera.IssueCode);
        var zone = Assert.Single(camera.Zones);
        var snapshot = Assert.Single(zone.Rules);
        Assert.Equal(("INCIDENT", code, mode, (Guid?)type.IncidentTypeId),
            (snapshot.OutcomeType, snapshot.Code, snapshot.Mode, snapshot.IncidentTypeId));
        Assert.Equal(mode == "OBSTRUCTION" ? ["cardboard box"] : null, snapshot.ObstructionPrompts);
        Assert.Null(snapshot.EventTypeId);
        Assert.Equal(.7m, zone.Confidence);
        Assert.NotEmpty(zone.Roi);
    }

    [Theory]
    [InlineData("{\"minConfidence\":1.1}")]
    [InlineData("{\"minBlockRatio\":-0.1}")]
    [InlineData("{\"diffThreshold\":4}")]
    [InlineData("{\"diffThreshold\":22.5}")]
    [InlineData("{\"referenceVersion\":-1}")]
    [InlineData("{\"referenceVersion\":0.5}")]
    [InlineData("{\"minConfidence\":null}")]
    [InlineData("[]")]
    public async Task InvalidHazardParametersAreRejectedBeforeMutation(string parameters)
    {
        var h = new MonitoringSetupTests.Harness();
        var type = AddType(h, "PATHWAY_OBSTRUCTION");
        var request = Request(type.IncidentTypeId, parameters);
        await Assert.ThrowsAsync<DomainException>(() => h.Setup.Save(h.Zone.ZoneId,
            new MonitoringRequest("Invalid", Rules: [request], ExpectedUpdatedAt: h.Configuration.UpdatedAt), default));
        Assert.Empty(h.Store.Values.OfType<MonitoringRule>());
        Assert.Equal("Original", h.Configuration.Name);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("sla")]
    [InlineData("mapping")]
    [InlineData("objects")]
    public async Task ActivationRechecksHazardDependencies(string missing)
    {
        var h = new MonitoringSetupTests.Harness();
        var type = AddType(h, "PATHWAY_OBSTRUCTION");
        await h.Setup.Save(h.Zone.ZoneId, new MonitoringRequest("Hazard", Rules: [Request(type.IncidentTypeId)],
            ExpectedUpdatedAt: h.Configuration.UpdatedAt), default);
        if (missing == "type") type.Status = "INACTIVE";
        if (missing == "sla") h.Store.Values.RemoveAll(x => x is SlaPolicy);
        if (missing == "mapping") h.Store.Values.RemoveAll(x => x is IncidentTypeTaskType);
        if (missing == "objects") h.Store.Values.OfType<ObstructionObject>().Single().Status = "INACTIVE";
        Assert.False((await h.Setup.Review(h.Zone.ZoneId, default)).CanActivate);
    }

    [Fact]
    public async Task BothHazardsCoexistWithExistingPositionalEventSetup()
    {
        var h = new MonitoringSetupTests.Harness();
        h.AddCongestionRule();
        var eventType = Assert.Single(h.Store.Values.OfType<OperationalEventType>());
        var eventRuleId = Assert.Single(h.Store.Values.OfType<MonitoringRule>()).RuleId;
        var spill = AddType(h, "SPILL_BROKEN_EQUIPMENT");
        var obstruction = AddType(h, "PATHWAY_OBSTRUCTION");
        var eventRequest = new MonitoringRuleRequest(eventType.EventTypeId, 3, 5, "PEOPLE_PER_M2",
            WarningExitThreshold: 2, CriticalExitThreshold: 4);
        var saved = await h.Setup.Save(h.Zone.ZoneId, new MonitoringRequest("Mixed", Rules:
            [eventRequest, Request(spill.IncidentTypeId), Request(obstruction.IncidentTypeId)],
            ExpectedUpdatedAt: h.Configuration.UpdatedAt), default);
        Assert.Equal(3, saved.Rules.Length);
        Assert.Equal(eventRuleId, Assert.Single(saved.Rules, r => r.OutcomeType == "OPERATIONAL_EVENT").RuleId);
        Assert.Equal(2, saved.Rules.Count(r => r.OutcomeType == "INCIDENT"));
        await h.Setup.Activate(h.Zone.ZoneId, true, saved.UpdatedAt, default);
        var zone = Assert.Single(Assert.Single(await new MonitoringSnapshotReader(h.Store).ReadAll(default)).Zones);
        Assert.Null(zone.IssueCode);
        Assert.Single(zone.Rules, r => r.OutcomeType == "OPERATIONAL_EVENT");
        Assert.Equal(new[] { "OBSTRUCTION", "SPILL" }, zone.Rules.Where(r => r.OutcomeType == "INCIDENT").Select(r => r.Mode).Order());
    }

    [Fact]
    public async Task DuplicateIncidentTargetIsRejectedBeforeMutation()
    {
        var h = new MonitoringSetupTests.Harness();
        var type = AddType(h, "PATHWAY_OBSTRUCTION");
        var error = await Assert.ThrowsAsync<DomainException>(() => h.Setup.Save(h.Zone.ZoneId,
            new MonitoringRequest("Duplicate", Rules: [Request(type.IncidentTypeId), Request(type.IncidentTypeId)],
                ExpectedUpdatedAt: h.Configuration.UpdatedAt), default));
        Assert.Equal("DUPLICATE_RULE", error.Code);
        Assert.Empty(h.Store.Values.OfType<MonitoringRule>());
    }

    [Fact]
    public async Task EditingTheObjectListChangesPromptsAndFingerprintOfActiveMonitoring()
    {
        var h = new MonitoringSetupTests.Harness();
        var type = AddType(h, "PATHWAY_OBSTRUCTION");
        var saved = await h.Setup.Save(h.Zone.ZoneId, new MonitoringRequest("Hazard", Rules: [Request(type.IncidentTypeId)],
            ExpectedUpdatedAt: h.Configuration.UpdatedAt), default);
        await h.Setup.Activate(h.Zone.ZoneId, true, saved.UpdatedAt, default);
        var catalog = new ObstructionObjectCatalog(h.Store, new MonitoringSetupTests.User("ADMIN"), new DisplayClock());
        var before = Assert.Single(await new MonitoringSnapshotReader(h.Store).ReadAll(default));

        await catalog.Create(new("Pallet", " Wooden   Pallet "), default);

        var after = Assert.Single(await new MonitoringSnapshotReader(h.Store).ReadAll(default));
        Assert.Equal(["cardboard box", "wooden pallet"], Assert.Single(Assert.Single(after.Zones).Rules).ObstructionPrompts!);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);

        // The last active object cannot disappear while a camera is using the list.
        foreach (var item in (await catalog.List(default)).Skip(1)) await catalog.Update(item.ObstructionObjectId, new(item.Name, item.Prompt, "INACTIVE"), default);
        var last = Assert.Single(await catalog.List(default), o => o.Status == "ACTIVE");
        var error = await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            catalog.Update(last.ObstructionObjectId, new(last.Name, last.Prompt, "INACTIVE"), default));
        Assert.Equal("OBSTRUCTION_OBJECT_IN_USE", error.Code);
    }

    private static MonitoringRuleRequest Request(Guid id, string? parameters = null) =>
        new(OutcomeType: "INCIDENT", IncidentTypeId: id, SustainSec: 5, ClearDurationSec: 1, ParametersJson: parameters);

    internal static IncidentType AddType(MonitoringSetupTests.Harness h, string code)
    {
        var type = new IncidentType { IncidentTypeId = Guid.NewGuid(), Code = code, Name = code };
        var task = new TaskType { TaskTypeId = Guid.NewGuid(), Code = "TEST", Name = "Respond", RequiredSpecialtyId = Guid.NewGuid() };
        h.Store.Values.AddRange([type, task,
            new IncidentTypeTaskType { IncidentTypeId = type.IncidentTypeId, TaskTypeId = task.TaskTypeId },
            new SlaPolicy { PolicyId = Guid.NewGuid(), IncidentTypeId = type.IncidentTypeId, ProblemDomain = "INCIDENT",
                IsEnabled = true, Version = 1, PriorityCode = "HIGH", ResponseTargetSec = 30,
                ResolutionTargetSec = 300, OfferTimeoutSec = 15, WarningPercent = 80 }]);
        if (code == "PATHWAY_OBSTRUCTION") h.Store.Values.Add(new ObstructionObject { ObstructionObjectId = Guid.NewGuid(), Name = "Box", Prompt = "cardboard box" });
        return type;
    }

    private sealed class UnreadySchema : IMonitoringIncidentQueries
    {
        public Task EnsureSchema(CancellationToken ct) => Task.FromException(new Supermarket.Application.ApplicationException(
            "MONITORING_SCHEMA_NOT_READY", "V30 is required.", 503));
        public Task<IncidentFeedView> PageForCamera(Guid cameraId, IncidentFeedQuery query, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
