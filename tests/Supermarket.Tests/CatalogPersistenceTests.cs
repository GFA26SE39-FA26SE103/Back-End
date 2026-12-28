using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence;
using Xunit;
using Db = Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Tests;

/// <summary>Real EF store and isolated SQL; each refresh uses a new context. Never connects to team databases.</summary>
public sealed class CatalogPersistenceTests
{
    private static readonly ICurrentUser Admin = new MonitoringSetupTests.User("ADMIN");
    private sealed class Clock : IClock { public DateTime UtcNow => DateTime.UtcNow; }
    private static Db.AppDbContext Context(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite(connection).Options);
    private static EfSetupStore Store(Db.AppDbContext db) => new(db, new Clock());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatedTypeSurvivesRefresh(bool operational)
    {
        await using var connection = await Open();
        Guid id;
        await using (var write = Context(connection))
        {
            id = operational
                ? (await new OperationalEventTypeCatalog(Store(write), Admin).Create(new("CUSTOM", "Custom", null, "PEOPLE_COUNT"), default)).EventTypeId
                : (await new IncidentTypeCatalog(Store(write), Admin).Create(new("CUSTOM", "Custom", null, true), default)).IncidentTypeId;
        }
        await using var read = Context(connection);
        if (operational)
            Assert.Equal(id, Assert.Single(await new OperationalEventTypeCatalog(Store(read), Admin).List(default)).EventTypeId);
        else
            Assert.Equal(id, Assert.Single(await new MonitoringSetup(Store(read), Admin).IncidentTypes(default)).IncidentTypeId);
    }

    [Fact]
    public async Task ObstructionObjectSurvivesRefreshAndEdit()
    {
        await using var connection = await Open();
        Guid id;
        await using (var write = Context(connection))
            id = (await new ObstructionObjectCatalog(Store(write), Admin, new Clock()).Create(new("Pallet", "Pallet"), default)).ObstructionObjectId;
        await using (var edit = Context(connection))
            await new ObstructionObjectCatalog(Store(edit), Admin, new Clock()).Update(id, new("Wooden pallet", "wooden pallet", "INACTIVE"), default);
        await using var read = Context(connection);
        Assert.Equal(new ObstructionObjectView(id, "Wooden pallet", "wooden pallet", "INACTIVE"),
            Assert.Single(await new ObstructionObjectCatalog(Store(read), Admin, new Clock()).List(default)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditedTypeAndDeactivationSurviveRefresh(bool operational)
    {
        await using var connection = await Open();
        var id = await SeedType(connection, operational);
        await using (var write = Context(connection))
        {
            if (operational)
                await new OperationalEventTypeCatalog(Store(write), Admin).Update(id, new("Renamed", "Details", "PEOPLE_COUNT", "INACTIVE"), default);
            else
                await new IncidentTypeCatalog(Store(write), Admin).Update(id, new("Renamed", "Details", true, "INACTIVE"), default);
        }
        await using (var read = Context(connection))
        {
            if (operational)
            {
                var row = Assert.Single(await new OperationalEventTypeCatalog(Store(read), Admin).List(default));
                Assert.Equal(("Renamed", "Details", "INACTIVE"), (row.Name, row.Description, row.Status));
            }
            else
            {
                var row = Assert.Single(await new MonitoringSetup(Store(read), Admin).IncidentTypes(default));
                Assert.Equal(("Renamed", "Details", "INACTIVE", true), (row.Name, row.Description, row.Status, row.RequiresBeforePhoto));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletePersistsDeactivationWithoutRemovingHistory(bool operational)
    {
        await using var connection = await Open();
        var id = await SeedType(connection, operational);
        await using (var write = Context(connection))
        {
            if (operational)
                await new OperationalEventTypeCatalog(Store(write), Admin).Delete(id, default);
            else
                await new IncidentTypeCatalog(Store(write), Admin).Delete(id, default);
        }
        await using var read = Context(connection);
        if (operational)
            Assert.Equal("INACTIVE", Assert.Single(await read.OperationalEventTypes.AsNoTracking().ToListAsync()).Status);
        else
            Assert.Equal("INACTIVE", Assert.Single(await read.IncidentTypes.AsNoTracking().ToListAsync()).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlaCreateAndEditSurviveRefresh(bool operational)
    {
        await using var connection = await Open();
        var id = await SeedType(connection, operational);
        for (var version = 1; version <= 2; version++)
        {
            await using (var write = Context(connection))
            {
                int? expected = version == 1 ? null : version - 1;
                if (operational)
                    await new OperationalEventSlaPolicies(Store(write), Admin).Save(id, new(expected, true, "CRITICAL", 60 * version, 900, 20, 80), default);
                else
                    await new IncidentSlaPolicies(Store(write), Admin).Save(id, new(expected, true, "CRITICAL", 60 * version, 900, 20, 80), default);
            }
            await using var read = Context(connection);
            var policy = Assert.Single(await read.Slapolicies.AsNoTracking().ToListAsync());
            Assert.Equal((version, 60 * version, "CRITICAL"), (policy.Version, policy.ResponseTargetSec, policy.PriorityCode));
            var history = await read.AuditLogs.AsNoTracking().Where(a => a.EntityType == "SLAPolicy" && a.EntityId == policy.PolicyId).ToListAsync();
            Assert.Equal(version, history.Count);
            Assert.Contains(history, a => a.NewValuesJson!.Contains($"\"version\":{version},") && a.NewValuesJson.Contains("\"entityName\":\"Original\""));
        }
    }

    private static async Task<Guid> SeedType(SqliteConnection connection, bool operational)
    {
        var id = Guid.NewGuid();
        await using var db = Context(connection);
        var now = DateTime.UtcNow;
        if (operational)
            db.OperationalEventTypes.Add(new Db.OperationalEventType { EventTypeId = id, Code = "CUSTOM", Name = "Original",
                MeasurementType = "PEOPLE_COUNT", Status = "INACTIVE", CreatedAt = now, UpdatedAt = now });
        else
            db.IncidentTypes.Add(new Db.IncidentType { IncidentTypeId = id, Code = "CUSTOM", Name = "Original",
                Status = "ACTIVE", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<SqliteConnection> Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE TaskType (task_type_id TEXT PRIMARY KEY, code TEXT NOT NULL UNIQUE, name TEXT NOT NULL,
                description TEXT, required_specialty_id TEXT, status TEXT NOT NULL, source_category TEXT NOT NULL);
            CREATE TABLE IncidentType (incident_type_id TEXT PRIMARY KEY, code TEXT NOT NULL UNIQUE, name TEXT NOT NULL,
                description TEXT, requires_before_photo INTEGER NOT NULL, status TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE OperationalEventType (event_type_id TEXT PRIMARY KEY, code TEXT NOT NULL UNIQUE, name TEXT NOT NULL,
                description TEXT, measurement_type TEXT NOT NULL, status TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE MonitoringRule (rule_id TEXT PRIMARY KEY, config_id TEXT, warning_threshold NUMERIC, critical_threshold NUMERIC,
                threshold_unit TEXT, sustain_sec INTEGER, cooldown_sec INTEGER, parameters_json TEXT, enabled INTEGER,
                created_at TEXT, updated_at TEXT, event_type_id TEXT, incident_type_id TEXT, outcome_type TEXT, clear_duration_sec INTEGER);
            CREATE TABLE SLAPolicy (policy_id TEXT PRIMARY KEY, is_enabled INTEGER NOT NULL DEFAULT 1, version INTEGER NOT NULL,
                created_at TEXT NOT NULL, updated_at TEXT NOT NULL, problem_domain TEXT NOT NULL, event_type_id TEXT,
                incident_type_id TEXT, priority_code TEXT NOT NULL, response_target_sec INTEGER NOT NULL,
                resolution_target_sec INTEGER NOT NULL, offer_timeout_sec INTEGER NOT NULL, warning_percent INTEGER NOT NULL, task_type_id TEXT);
            CREATE TABLE MonitoringConfiguration (config_id TEXT PRIMARY KEY, zone_id TEXT, name TEXT, confidence_threshold NUMERIC,
                status TEXT, created_by_user_id TEXT, created_at TEXT, updated_at TEXT);
            CREATE TABLE ObstructionObject (obstruction_object_id TEXT PRIMARY KEY, name TEXT NOT NULL, prompt TEXT NOT NULL UNIQUE,
                status TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE AuditLog (audit_log_id TEXT PRIMARY KEY, user_id TEXT, action TEXT NOT NULL, entity_type TEXT NOT NULL, entity_id TEXT,
                old_values_json TEXT, new_values_json TEXT, reason TEXT, ip_address TEXT, created_at TEXT NOT NULL, result_status TEXT);
            """;
        await command.ExecuteNonQueryAsync();
        return connection;
    }
}
