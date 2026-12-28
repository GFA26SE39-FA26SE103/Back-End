using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence;
using Db = Supermarket.Infrastructure.Persistence.Scaffolded;
using Domain = Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

public sealed class HazardPersistenceMappingTests
{
    [Fact]
    public async Task IncidentRuleRoundTripsNullScalarsThroughTheActualMapperWithoutSql()
    {
        using var db = Context();
        var store = new EfSetupStore(db, new Clock());
        var rule = new Domain.MonitoringRule { RuleId = Guid.NewGuid(), ConfigId = Guid.NewGuid(),
            OutcomeType = "INCIDENT", IncidentTypeId = Guid.NewGuid(), SustainSec = 5, ClearDurationSec = 1 };
        await store.Add(rule);
        var row = Assert.Single(db.MonitoringRules.Local);
        Assert.Null(row.WarningThreshold); Assert.Null(row.CriticalThreshold); Assert.Null(row.ThresholdUnit);
        Assert.Equal(rule.IncidentTypeId, row.IncidentTypeId);
        var loaded = Assert.IsType<Domain.MonitoringRule>(await store.Find<Domain.MonitoringRule>(rule.RuleId));
        Assert.Null(loaded.WarningThreshold); Assert.Null(loaded.CriticalThreshold); Assert.Null(loaded.ThresholdUnit);
        Assert.Equal(rule.IncidentTypeId, loaded.IncidentTypeId);
    }

    [Fact]
    public void EfModelMatchesV30ColumnsAndIncidentForeignKey()
    {
        using var db = Context();
        var rule = db.Model.FindEntityType(typeof(Db.MonitoringRule))!;
        Assert.True(rule.FindProperty("WarningThreshold")!.IsNullable);
        Assert.True(rule.FindProperty("CriticalThreshold")!.IsNullable);
        Assert.True(rule.FindProperty("ThresholdUnit")!.IsNullable);
        Assert.Equal("incident_type_id", rule.FindProperty("IncidentTypeId")!.GetColumnName());
        Assert.Contains(rule.GetForeignKeys(), fk => fk.PrincipalEntityType.ClrType == typeof(Db.IncidentType)
            && fk.Properties.Single().Name == "IncidentTypeId");
        var incidentIndex = Assert.Single(rule.GetIndexes(), index => index.GetDatabaseName() == "UX_MonitoringRule_Config_IncidentType");
        Assert.True(incidentIndex.IsUnique);
        Assert.Equal(new[] { "ConfigId", "IncidentTypeId" }, incidentIndex.Properties.Select(property => property.Name));
        Assert.Equal("([outcome_type]=N'INCIDENT' AND [incident_type_id] IS NOT NULL)", incidentIndex.GetFilter());
        var detection = db.Model.FindEntityType(typeof(Db.IncidentDetection))!;
        Assert.Null(detection.FindProperty("DetectorCode"));
        Assert.True(detection.FindProperty("TrackId")!.IsNullable);
        Assert.Equal(30, detection.FindProperty("DetectionMethod")!.GetMaxLength());
    }

    private static Db.AppDbContext Context() => new(new DbContextOptionsBuilder<Db.AppDbContext>()
        .UseSqlServer("Server=localhost;Database=mapper-only;Integrated Security=true;TrustServerCertificate=true").Options);
    private sealed class Clock : IClock { public DateTime UtcNow => DateTime.UnixEpoch; }
}
