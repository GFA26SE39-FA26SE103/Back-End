using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Caching;
using Store = Supermarket.Domain.Supermarket;
using AppError = Supermarket.Application.ApplicationException;
using Xunit;
namespace Supermarket.Tests;

public sealed class ConfigurationManagementTests
{
    [Fact]
    public async Task FloorMetadataAndStoreListRefreshAfterFloorWrites()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var supermarket = new Store { SupermarketId = Guid.NewGuid() };
        store.Values.Add(supermarket);
        var cache = new RedisReadCache(NullLogger<RedisReadCache>.Instance, new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var admin = new StoreSetup(store, new MonitoringSetupTests.User("ADMIN"), cache: cache);
        Assert.Empty(await admin.Floors(supermarket.SupermarketId, default));

        var floor = await admin.SaveFloor(null, supermarket.SupermarketId, new(1, "Before", null, null, null), default);
        Assert.Equal("Before", Assert.Single(await admin.Floors(supermarket.SupermarketId, default)).Name);
        Assert.Equal("Before", (await admin.Floor(floor.FloorId, default)).Name);

        await admin.UpdateFloorDetails(floor.FloorId, new(1, "After"), default);
        Assert.Equal("After", Assert.Single(await admin.Floors(supermarket.SupermarketId, default)).Name);
        Assert.Equal("After", (await admin.Floor(floor.FloorId, default)).Name);

        await admin.DeleteFloor(floor.FloorId, default);
        Assert.Empty(await admin.Floors(supermarket.SupermarketId, default));
        Assert.Equal(404, (await Assert.ThrowsAsync<AppError>(() => admin.Floor(floor.FloorId, default))).Status);
    }

    [Fact]
    public async Task CachedFloorZonesReloadAfterCreateUpdateAndDelete()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var floor = new Floor { FloorId = Guid.NewGuid() };
        store.Values.Add(floor);
        var cache = new RedisReadCache(NullLogger<RedisReadCache>.Instance, new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var admin = new StoreSetup(store, new MonitoringSetupTests.User("ADMIN"), cache: cache);
        var viewer = new StoreSetup(store, new MonitoringSetupTests.User("OPERATOR"), cache: cache);
        var request = new ZoneRequest("TEST", "Original", "AISLES", [new(0, 0), new(1, 0), new(1, 1), new(0, 1)]);

        Assert.Empty(await viewer.Zones(floor.FloorId, default));

        var created = await admin.SaveZone(null, floor.FloorId, request, default);
        Assert.Equal("Original", Assert.Single(await viewer.Zones(floor.FloorId, default)).Name);

        // A read is served from the existing snapshot until the successful write invalidates it.
        Assert.Single(store.Values.OfType<Zone>()).Name = "Intermediate";
        Assert.Equal("Original", Assert.Single(await viewer.Zones(floor.FloorId, default)).Name);
        await admin.SaveZone(created.ZoneId, null, request with { Name = "Updated" }, default);
        Assert.Equal("Updated", Assert.Single(await viewer.Zones(floor.FloorId, default)).Name);

        await admin.DeleteZone(created.ZoneId, default);
        Assert.Empty(await viewer.Zones(floor.FloorId, default));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task CheckoutRuleCatalogReportsTheEnvironmentCapability(bool enabled)
    {
        var (h, _, _) = World();
        h.AddRule("EXCESSIVE_WAITING_TIME", "WAITING_TIME", "MINUTES");
        h.AddRule("CHECKOUT_CAPACITY_ISSUE", "CHECKOUT_CAPACITY", "PEOPLE_PER_STAFFED_COUNTER");
        var setup = new MonitoringSetup(h.Store, new MonitoringSetupTests.User("ADMIN"),
            checkoutOptions: new CheckoutMonitoringOptions { AiContractEnabled = enabled });

        var catalog = await setup.EventTypes(default);
        var wait = Assert.Single(catalog, item => item.Code == "EXCESSIVE_WAIT");
        var capacity = Assert.Single(catalog, item => item.Code == "CHECKOUT_CAPACITY");
        Assert.Equal("MINUTES", wait.ThresholdUnit);
        Assert.Equal(4m, wait.DefaultWarningThreshold);
        Assert.Equal(8m, wait.DefaultCriticalThreshold);
        Assert.Equal(enabled, wait.Supported);
        Assert.Equal(enabled, capacity.Supported);
        Assert.Equal(enabled, Assert.Single(wait.MeasurementOptions!).Supported);
        Assert.Equal(enabled ? null : "Checkout AI is disabled in this environment.", wait.UnsupportedReason);
    }

    [Fact]
    public async Task ZonePatchPreservesOmittedAreaAndCanSetOrClearMeasuredArea()
    {
        var (h, _, _) = World();
        var setup = new StoreSetup(h.Store, new MonitoringSetupTests.User("ADMIN"));
        Point[] rectangle = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
        var request = new ZoneRequest("TEST", "Zone", "AISLES", rectangle);
        var created = await setup.SaveZone(null, h.Zone.FloorId, request with { AreaM2 = 5.25m }, default);
        Assert.Equal(5.25m, created.AreaM2);

        var omitted = JsonSerializer.Deserialize<ZoneRequest>(
            JsonSerializer.Serialize(new { request.Code, request.Name, request.ZoneType, request.MapPolygon }))!;
        var preserved = await setup.SaveZone(created.ZoneId, null, omitted, default);
        Assert.Equal(5.25m, preserved.AreaM2);
        Assert.Equal("INVALID_ZONE_AREA", (await Assert.ThrowsAsync<DomainException>(() => setup.SaveZone(
            created.ZoneId, null, request with { AreaM2 = 0.001m }, default))).Code);

        var cleared = await setup.SaveZone(created.ZoneId, null, request with { AreaM2 = null }, default);
        Assert.Null(cleared.AreaM2);
    }

    [Fact]
    public async Task ZoneAreaCannotChangeWhileCongestionIsActive()
    {
        var h = new MonitoringSetupTests.Harness();
        h.AddCongestionRule();
        h.Configuration.Status = "ACTIVE";
        h.Store.Values.Add(new Floor { FloorId = h.Zone.FloorId });
        var setup = new StoreSetup(h.Store, new MonitoringSetupTests.User("ADMIN"));
        Point[] rectangle = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
        var request = new ZoneRequest("TEST", "Zone", "AISLES", rectangle);
        Assert.Equal("MONITORING_ACTIVE", (await Assert.ThrowsAsync<AppError>(() => setup.SaveZone(
            h.Zone.ZoneId, null, request with { AreaM2 = 2 }, default))).Code);
        Assert.Equal(1m, h.Zone.AreaM2);
        Assert.Equal(1m, (await setup.SaveZone(h.Zone.ZoneId, null, request with { AreaM2 = 1 }, default)).AreaM2);
        h.Configuration.Status = "INACTIVE";
        Assert.Equal(2m, (await setup.SaveZone(h.Zone.ZoneId, null, request with { AreaM2 = 2 }, default)).AreaM2);
    }

    private static (MonitoringSetupTests.Harness H, Floor Floor, Store Store) World()
    {
        var h = new MonitoringSetupTests.Harness(); h.AddRule();
        var store = new Store { SupermarketId = Guid.NewGuid(), Name = "Default store" };
        var floor = new Floor { FloorId = h.Zone.FloorId, SupermarketId = store.SupermarketId, FloorNumber = 1, Name = "Ground floor", MapAssetUrl = "http://api/floors/map?v=current", MapWidth = 1200, MapHeight = 800 };
        h.Store.Values.AddRange([store, floor]);
        return (h, floor, store);
    }

    [Theory, InlineData("DRAFT"), InlineData("INACTIVE")]
    public async Task DeleteRemovesOnlyTheSelectedConfigurationAndRules(string status)
    {
        var (h, floor, _) = World(); h.Configuration.Status = status;
        var other = new MonitoringConfiguration { ConfigId = Guid.NewGuid(), ZoneId = Guid.NewGuid(), Name = "Other" };
        var otherRule = new MonitoringRule { RuleId = Guid.NewGuid(), ConfigId = other.ConfigId };
        h.Store.Values.AddRange([other, otherRule]);
        var spatial = JsonSerializer.Serialize(h.Store.Values.Where(e => e is Floor or Zone or Camera or CameraConnection or CameraZoneMapping));
        await h.Setup.Delete(h.Zone.ZoneId, new(h.Configuration.ConfigId, h.Configuration.UpdatedAt), default);
        Assert.DoesNotContain(h.Configuration, h.Store.Values);
        Assert.DoesNotContain(h.Store.Values.OfType<MonitoringRule>(), r => r.ConfigId == h.Configuration.ConfigId);
        Assert.Contains(other, h.Store.Values); Assert.Contains(otherRule, h.Store.Values);
        Assert.Equal(spatial, JsonSerializer.Serialize(h.Store.Values.Where(e => e is Floor or Zone or Camera or CameraConnection or CameraZoneMapping)));
        var overview = await new SetupOverview(h.Store, new MonitoringSetupTests.User("ADMIN"), new Clock(), new CameraHealthRuntimeState()).Get(default);
        Assert.Null(overview.Floors.Single(f => f.FloorId == floor.FloorId).Zones.Single().Configuration);
    }

    [Theory, InlineData("active", "MONITORING_ACTIVE"), InlineData("stale", "CONFIGURATION_CHANGED"), InlineData("replacement", "CONFIGURATION_CHANGED")]
    public async Task DeleteRejectsActiveOrChangedConfigurationWithoutRemovingAnything(string state, string code)
    {
        var (h, _, _) = World();
        if (state == "active") h.Configuration.Status = "ACTIVE";
        var request = new MonitoringDeleteRequest(state == "replacement" ? Guid.NewGuid() : h.Configuration.ConfigId,
            state == "stale" ? DateTime.UnixEpoch : h.Configuration.UpdatedAt);
        var before = JsonSerializer.Serialize(h.Store.Values);
        Assert.Equal(code, (await Assert.ThrowsAsync<AppError>(() => h.Setup.Delete(h.Zone.ZoneId, request, default))).Code);
        Assert.Equal(before, JsonSerializer.Serialize(h.Store.Values));
    }

    [Fact]
    public async Task DeleteDetachesRuleReferencesButRetainsHistoricalEvidence()
    {
        var (h, _, _) = World();
        var rule = h.Store.Values.OfType<MonitoringRule>().Single();
        var evidence = new OperationalEvent { EventId = Guid.NewGuid(), CameraId = h.Camera.CameraId,
            ZoneId = h.Zone.ZoneId, RuleId = rule.RuleId, MetricValue = 5,
            MetadataJson = "{\"warningThreshold\":3,\"configurationVersion\":\"old\"}" };
        h.Store.Values.Add(evidence);
        await h.Setup.Delete(h.Zone.ZoneId, new(h.Configuration.ConfigId, h.Configuration.UpdatedAt), default);
        var retained = Assert.Single(h.Store.Values.OfType<OperationalEvent>());
        Assert.Null(retained.RuleId);
        Assert.Equal(evidence.EventId, retained.EventId);
        Assert.Equal(h.Zone.ZoneId, retained.ZoneId);
        Assert.Equal(5, retained.MetricValue);
        Assert.Equal("{\"warningThreshold\":3,\"configurationVersion\":\"old\"}", retained.MetadataJson);
    }

    [Fact]
    public async Task DeletedZoneCanHaveANewDraftAndOldDeleteCannotRemoveTheReplacement()
    {
        var (h, _, _) = World();
        var oldRequest = new MonitoringDeleteRequest(h.Configuration.ConfigId, h.Configuration.UpdatedAt);
        var type = h.Store.Values.OfType<IncidentType>().Single();
        await h.Setup.Delete(h.Zone.ZoneId, oldRequest, default);
        var saved = await h.Setup.Save(h.Zone.ZoneId, new("Replacement", Rules: [new(h.Store.Values.OfType<OperationalEventType>().Single().EventTypeId, 3, 5, "PEOPLE", WarningExitThreshold: 2, CriticalExitThreshold: 4)]), default);
        Assert.NotEqual(oldRequest.ConfigId, saved.ConfigId);
        Assert.Equal("CONFIGURATION_CHANGED", (await Assert.ThrowsAsync<AppError>(() => h.Setup.Delete(h.Zone.ZoneId, oldRequest, default))).Code);
        Assert.Equal(saved.ConfigId, (await h.Setup.Get(h.Zone.ZoneId, default)).ConfigId);
    }

    [Fact]
    public async Task FloorDetailsRetainTheCurrentMapZonesAndCameras()
    {
        var (h, floor, store) = World();
        // The map changed after the editor opened. The details request carries no old asset metadata.
        floor.MapAssetUrl = "http://api/floors/map?v=new-upload"; floor.MapWidth = 1600; floor.MapHeight = 900;
        var spatial = JsonSerializer.Serialize(h.Store.Values.Where(e => e is Zone or Camera or CameraZoneMapping));
        var setup = new StoreSetup(h.Store, new MonitoringSetupTests.User("ADMIN"));
        var saved = await setup.UpdateFloorDetails(floor.FloorId, new(2, "  Upper floor  "), default);
        Assert.Equal("Upper floor", saved.Name); Assert.Equal(2, saved.FloorNumber);
        Assert.Equal(store.SupermarketId, saved.SupermarketId); Assert.Equal(floor.FloorId, saved.FloorId);
        Assert.Equal("http://api/floors/map?v=new-upload", saved.MapAssetUrl);
        Assert.Equal(1600, saved.MapWidth); Assert.Equal(900, saved.MapHeight);
        Assert.Equal(spatial, JsonSerializer.Serialize(h.Store.Values.Where(e => e is Zone or Camera or CameraZoneMapping)));
    }

    [Fact]
    public async Task DuplicateFloorNumberAndInvalidNameDoNotChangeTheFloor()
    {
        var (h, floor, store) = World();
        h.Store.Values.Add(new Floor { FloorId = Guid.NewGuid(), SupermarketId = store.SupermarketId, FloorNumber = 2 });
        var before = JsonSerializer.Serialize(floor);
        var setup = new StoreSetup(h.Store, new MonitoringSetupTests.User("ADMIN"));
        Assert.Equal("DUPLICATE", (await Assert.ThrowsAsync<AppError>(() => setup.UpdateFloorDetails(floor.FloorId, new(2, "Changed"), default))).Code);
        await Assert.ThrowsAsync<DomainException>(() => setup.UpdateFloorDetails(floor.FloorId, new(1, " "), default));
        Assert.Equal(before, JsonSerializer.Serialize(floor));
    }

    [Fact]
    public async Task DeleteZoneRemovesItsAdjacencyButPreservesOtherZones()
    {
        var (h, floor, _) = World();
        var removable = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId, Code = "TEMP", Name = "Temporary" };
        var neighbor = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId, Code = "NEXT", Name = "Neighbor" };
        var adjacency = new ZoneAdjacency { ZoneId = removable.ZoneId, AdjacentZoneId = neighbor.ZoneId };
        h.Store.Values.AddRange([removable, neighbor, adjacency]);

        await new StoreSetup(h.Store, new MonitoringSetupTests.User("ADMIN")).DeleteZone(removable.ZoneId, default);

        Assert.DoesNotContain(removable, h.Store.Values);
        Assert.DoesNotContain(adjacency, h.Store.Values);
        Assert.Contains(neighbor, h.Store.Values);
    }

    [Fact]
    public async Task DeleteZoneRejectsOperationallyReferencedZone()
    {
        var (h, _, _) = World();
        var before = JsonSerializer.Serialize(h.Store.Values);

        var error = await Assert.ThrowsAsync<AppError>(() =>
            new StoreSetup(h.Store, new MonitoringSetupTests.User("ADMIN")).DeleteZone(h.Zone.ZoneId, default));

        Assert.Equal("ZONE_IN_USE", error.Code);
        Assert.Equal($"Cannot delete {h.Zone.Name}. Still used by monitoring.", error.Message);
        Assert.Equal(before, JsonSerializer.Serialize(h.Store.Values));
    }

    [Theory, InlineData(null, 401), InlineData("OPERATOR", 403), InlineData("MANAGER", 403), InlineData("STAFF", 403), InlineData("ADMIN", 200)]
    public async Task ZoneUsageRequiresAdminAndReportsDraftRulesAndAssignments(string? role, int expected)
    {
        var (h, _, _) = World();
        h.Configuration.Status = "DRAFT";
        h.AddCongestionRule();
        var staff = new UserAccount { UserId = Guid.NewGuid(), FullName = "Floor Staff A" };
        var shift = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = staff.UserId };
        h.Store.Values.AddRange([staff, shift, new StaffZoneAssignment { ZoneId = h.Zone.ZoneId, ShiftAssignmentId = shift.ShiftAssignmentId }]);

        await using var factory = new SetupOverviewTests.Factory(h.Store);
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);

        var response = await client.GetAsync($"/api/zones/{h.Zone.ZoneId}/usage");
        Assert.Equal((HttpStatusCode)expected, response.StatusCode);
        if (expected != 200) return;

        var usage = Assert.IsType<ZoneUsageView>(await response.Content.ReadFromJsonAsync<ZoneUsageView>());
        var monitoring = Assert.IsType<ZoneMonitoringUsageView>(usage.Monitoring);
        Assert.Equal("DRAFT", monitoring.Status);
        Assert.Contains(monitoring.Rules, rule => rule.Name == "OVERCROWDING_CONGESTION" && rule.Enabled);
        Assert.Equal("Floor Staff A", Assert.Single(usage.RecentStaffNames));
        Assert.Equal(1, Assert.Single(usage.Dependencies, dependency => dependency.Kind == "SHIFT").Count);
        Assert.DoesNotContain(usage.Dependencies, dependency => dependency.Kind == "CHECKOUT");
    }

    [Theory, InlineData("OPERATOR"), InlineData("MANAGER"), InlineData("STAFF")]
    public async Task ApplicationRejectsOtherRoles(string role)
    {
        var (h, floor, _) = World(); var current = new MonitoringSetupTests.User(role);
        await Assert.ThrowsAsync<AppError>(() => new MonitoringSetup(h.Store, current).Delete(h.Zone.ZoneId, new(h.Configuration.ConfigId, h.Configuration.UpdatedAt), default));
        await Assert.ThrowsAsync<AppError>(() => new StoreSetup(h.Store, current).UpdateFloorDetails(floor.FloorId, new(2, "Changed"), default));
    }

    [Theory, InlineData(null, 401), InlineData("OPERATOR", 403), InlineData("MANAGER", 403), InlineData("STAFF", 403), InlineData("ADMIN", 204)]
    public async Task DeleteEndpointRequiresAdminAndReturnsNoContent(string? role, int expected)
    {
        var (h, _, _) = World(); await using var factory = new SetupOverviewTests.Factory(h.Store);
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/zones/{h.Zone.ZoneId}/monitoring")
        { Content = JsonContent.Create(new MonitoringDeleteRequest(h.Configuration.ConfigId, h.Configuration.UpdatedAt)) };
        var response = await client.SendAsync(request);
        Assert.Equal((HttpStatusCode)expected, response.StatusCode);
        Assert.Equal(expected != 204, h.Store.Values.Contains(h.Configuration));
        if (expected == 204) Assert.Equal("", await response.Content.ReadAsStringAsync());
    }

    [Theory, InlineData(null, 401), InlineData("OPERATOR", 403), InlineData("MANAGER", 403), InlineData("STAFF", 403), InlineData("ADMIN", 200)]
    public async Task FloorDetailsEndpointRequiresAdminAndRetainsMap(string? role, int expected)
    {
        var (h, floor, _) = World(); await using var factory = new SetupOverviewTests.Factory(h.Store);
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);
        var response = await client.PatchAsJsonAsync($"/api/floors/{floor.FloorId}/details", new FloorDetailsRequest(0, "Lobby"));
        Assert.Equal((HttpStatusCode)expected, response.StatusCode);
        Assert.Equal(expected == 200 ? "Lobby" : "Ground floor", floor.Name);
        Assert.Equal("http://api/floors/map?v=current", floor.MapAssetUrl);
    }

    [Theory, InlineData(null, 401), InlineData("OPERATOR", 403), InlineData("MANAGER", 403), InlineData("STAFF", 403), InlineData("ADMIN", 204)]
    public async Task DeleteEmptyFloorEndpointRequiresAdmin(string? role, int expected)
    {
        var (h, otherFloor, store) = World();
        var floor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = store.SupermarketId, FloorNumber = 2, Name = "Empty floor" };
        h.Store.Values.Add(floor);
        await using var factory = new SetupOverviewTests.Factory(h.Store);
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);

        var response = await client.DeleteAsync($"/api/floors/{floor.FloorId}");
        Assert.Equal((HttpStatusCode)expected, response.StatusCode);
        Assert.Equal(expected != 204, h.Store.Values.Contains(floor));
        Assert.Contains(otherFloor, h.Store.Values);
        if (expected == 204)
            Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/floors/{floor.FloorId}")).StatusCode);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task DeleteFloorEndpointReturnsConflictForAnExistingZoneOrCamera(bool hasZone)
    {
        var (h, _, store) = World();
        var floor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = store.SupermarketId, FloorNumber = 2, Name = "Occupied floor" };
        Entity dependency = hasZone
            ? new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId }
            : new Camera { CameraId = Guid.NewGuid(), FloorId = floor.FloorId };
        h.Store.Values.AddRange([floor, dependency]);
        await using var factory = new SetupOverviewTests.Factory(h.Store);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");

        var response = await client.DeleteAsync($"/api/floors/{floor.FloorId}");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("FLOOR_IN_USE", await response.Content.ReadAsStringAsync());
        Assert.Contains(floor, h.Store.Values);
        Assert.Contains(dependency, h.Store.Values);
    }

    [Theory, InlineData(null, 401), InlineData("OPERATOR", 403), InlineData("MANAGER", 403), InlineData("STAFF", 403), InlineData("ADMIN", 204)]
    public async Task DeleteZoneEndpointRequiresAdmin(string? role, int expected)
    {
        var (h, floor, _) = World();
        var removable = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId, Code = "TEMP", Name = "Temporary" };
        h.Store.Values.Add(removable);
        await using var factory = new SetupOverviewTests.Factory(h.Store);
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);

        var response = await client.DeleteAsync($"/api/zones/{removable.ZoneId}");

        Assert.Equal((HttpStatusCode)expected, response.StatusCode);
        Assert.Equal(expected != 204, h.Store.Values.Contains(removable));
    }

    private sealed class Clock : IClock { public DateTime UtcNow => DateTime.UtcNow; }
}
