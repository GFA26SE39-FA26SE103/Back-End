using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class ManagerDashboardTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 3, 0, 0, DateTimeKind.Utc);
    private sealed class Clock : IClock { public DateTime UtcNow => Now; }
    private sealed class Schema(bool ready = true) : ITaskSchema { public Task<bool> Ready(CancellationToken ct) => Task.FromResult(ready); }
    private static (MonitoringSetupTests.MemoryStore Store, Guid Floor, Guid Zone) Seed()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var market = new Domain.Supermarket { SupermarketId = Guid.NewGuid() };
        var floor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = market.SupermarketId, Name = "Ground floor" };
        var zone = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId, Name = "Checkout" };
        store.Values.AddRange([market, floor, zone]);
        return (store, floor.FloorId, zone.ZoneId);
    }
    private static ManagerDashboard Service(MonitoringSetupTests.MemoryStore store, string role = "MANAGER", bool ready = true)
        => new(store, new MonitoringSetupTests.User(role), new Clock(), new(StoreCalendar.Zone(null)), new Schema(ready));
    private static WorkTask Work(Guid zone, string status = "OFFERED") => new()
    { TaskId = Guid.NewGuid(), ZoneId = zone, Title = "Clear queue", Status = status, CreatedAt = Now.AddDays(-20) };

    [Fact]
    public async Task CountsAllOutstandingRecordsAcrossDatesAndBeyondDisplayedRowsWithoutMutating()
    {
        var (store, _, zone) = Seed();
        for (var i = 0; i < 205; i++) store.Values.Add(Work(zone));
        store.Values.AddRange([
            Work(zone, "VERIFIED"), Work(zone, "CANCELLED"),
            new OperationalEvent { EventId = Guid.NewGuid(), ZoneId = zone, Status = "ACTIVE", Priority = "CRITICAL", DetectedAt = Now.AddDays(-40) },
            new OperationalEvent { EventId = Guid.NewGuid(), ZoneId = zone, Status = "CLEARED", DetectedAt = Now.AddDays(-1) },
            new Incident { IncidentId = Guid.NewGuid(), ZoneId = zone, Status = "DETECTED", Title = "Spill", CreatedAt = Now.AddDays(-9) },
            new Incident { IncidentId = Guid.NewGuid(), ZoneId = zone, Status = "MITIGATED", CreatedAt = Now.AddDays(-8) },
            new Incident { IncidentId = Guid.NewGuid(), ZoneId = zone, Status = "DISMISSED" },
            new Incident { IncidentId = Guid.NewGuid(), ZoneId = zone, Status = "CLOSED" },
            new Incident { IncidentId = Guid.NewGuid(), ZoneId = zone, Status = "DETECTED", ClosedAt = Now.AddMinutes(-1) }
        ]);
        var before = JsonSerializer.Serialize(store.Values.Cast<object>(), new JsonSerializerOptions { WriteIndented = true });
        var result = await Service(store).Get(default);
        Assert.Equal(205, result.Summary.ActiveTasks);
        Assert.Equal(205, result.Summary.TasksNeedingAttention);
        Assert.Equal(6, result.AttentionTasks.Length);
        Assert.Equal(1, result.Summary.ActiveEvents);
        Assert.Equal(1, result.Summary.CriticalEvents);
        Assert.Equal(2, result.Summary.OpenIncidents);
        Assert.Equal(3, result.OpenIssues.Length);
        Assert.Equal(Now, result.AsOf);
        Assert.Equal("Asia/Ho_Chi_Minh", result.TimeZone);
        Assert.Equal(before, JsonSerializer.Serialize(store.Values.Cast<object>(), new JsonSerializerOptions { WriteIndented = true }));
        Assert.Empty(store.Values.OfType<AuditLog>());
    }

    [Theory]
    [InlineData("OFFERED", -1, -1, false, 1, true, true)]
    [InlineData("OFFERED", 0, 0, false, 0, false, false)]
    [InlineData("ACCEPTED", -1, 10, true, 0, false, false)]
    [InlineData("SUBMITTED", -1, -1, true, 1, false, true)]
    [InlineData("IN_PROGRESS", -1, -1, true, 1, false, true)]
    [InlineData("VERIFIED", -1, -1, true, 0, false, false)]
    [InlineData("CANCELLED", -1, -1, false, 0, false, false)]
    public async Task OverdueCountsDistinctActiveTasksAndStopsResponseClockOnAcceptance(string status, int responseMinutes,
        int resolutionMinutes, bool accepted, int overdue, bool responseOverdue, bool resolutionOverdue)
    {
        var (store, _, zone) = Seed();
        var task = Work(zone, status);
        task.ResponseDeadlineAt = Now.AddMinutes(responseMinutes);
        task.ResolutionDeadlineAt = Now.AddMinutes(resolutionMinutes);
        task.AcceptedAt = accepted ? Now.AddHours(-1) : null;
        store.Values.Add(task);
        var result = await Service(store).Get(default);
        Assert.Equal(overdue, result.Summary.OverdueTasks);
        Assert.Equal(responseOverdue, result.AttentionTasks.Any(row => row.ResponseOverdue));
        Assert.Equal(resolutionOverdue, result.AttentionTasks.Any(row => row.ResolutionOverdue));
    }

    [Fact]
    public async Task MissingOrInvalidDeadlinesDoNotFabricateOverdueAndFutureOrOtherStoreRowsAreExcluded()
    {
        var (store, _, zone) = Seed();
        var task = Work(zone); task.ResponseDeadlineAt = task.CreatedAt.AddSeconds(-1);
        store.Values.Add(task);
        var future = Work(zone); future.CreatedAt = Now.AddSeconds(1); store.Values.Add(future);
        var outsideFloor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = Guid.NewGuid() };
        var outsideZone = new Zone { ZoneId = Guid.NewGuid(), FloorId = outsideFloor.FloorId };
        store.Values.AddRange([outsideFloor, outsideZone, Work(outsideZone.ZoneId),
            new Incident { IncidentId = Guid.NewGuid(), ZoneId = outsideZone.ZoneId },
            new OperationalEvent { EventId = Guid.NewGuid(), ZoneId = outsideZone.ZoneId, Status = "ACTIVE" },
            new Camera { CameraId = Guid.NewGuid(), FloorId = outsideFloor.FloorId }]);
        var result = await Service(store).Get(default);
        Assert.Equal(1, result.Summary.ActiveTasks);
        Assert.Equal(0, result.Summary.OverdueTasks);
        Assert.Equal(0, result.Summary.OpenIncidents);
        Assert.Equal(0, result.Summary.ActiveEvents);
        Assert.Equal(0, result.CameraSummary.Active);
    }

    [Fact]
    public async Task CameraHealthKeepsUnavailableAndInactiveSeparateAndNeverExposesConnections()
    {
        var (store, floor, _) = Seed();
        foreach (var (state, seen, enabled, active) in new[] {
            ("ONLINE", true, true, true), ("OFFLINE", true, true, true), ("DEGRADED", true, true, true),
            ("ONLINE", false, true, true), ("ONLINE", true, false, true), ("OFFLINE", true, true, false) })
        {
            var camera = new Camera { CameraId = Guid.NewGuid(), FloorId = floor, Status = active ? "ACTIVE" : "INACTIVE",
                HealthStatus = state, LastSeenAt = seen ? Now.AddMinutes(-1) : null, Code = state, Name = "Camera" };
            store.Values.AddRange([camera, new CameraConnection { CameraId = camera.CameraId, IsEnabled = enabled,
                StreamUri = "sensitive-stream", Username = "sensitive-user", CredentialSecretRef = "sensitive-secret" }]);
        }
        var result = await Service(store).Get(default);
        Assert.Equal(new DashboardCameraSummary(5, 1, 1, 1, 2, 1), result.CameraSummary);
        Assert.Equal(4, result.CameraAttention.Length);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task IncludesRecordedAndUnplacedCamerasWhileKeepingInactiveSeparate()
    {
        var (store, floor, _) = Seed();
        var live = new Camera { CameraId = Guid.NewGuid(), FloorId = floor, Status = "ACTIVE", Code = "LIVE",
            Name = "Recorded video", MapX = 0.2m, MapY = 0.3m };
        var missing = new Camera { CameraId = Guid.NewGuid(), FloorId = floor, Status = "ACTIVE", Code = "UNPLACED" };
        var recorded = new Camera { CameraId = Guid.NewGuid(), FloorId = floor, Status = "ACTIVE", Code = "DEMO",
            HealthStatus = "ONLINE", LastSeenAt = Now.AddMinutes(-1) };
        var inactiveRecorded = new Camera { CameraId = Guid.NewGuid(), FloorId = floor, Status = "INACTIVE" };
        store.Values.AddRange([live, missing, recorded, inactiveRecorded,
            new CameraConnection { CameraId = live.CameraId, SourceType = "LIVE" },
            new CameraConnection { CameraId = recorded.CameraId, SourceType = "RECORDED", IsEnabled = true },
            new CameraConnection { CameraId = inactiveRecorded.CameraId, SourceType = "RECORDED" }]);
        var result = await Service(store).Get(default);
        Assert.Equal(new DashboardCameraSummary(3, 1, 0, 0, 2, 1), result.CameraSummary);
        Assert.Equal(2, result.CameraAttention.Length);
        Assert.True(Assert.Single(result.CameraAttention, row => row.CameraId == live.CameraId).IsPlaced);
        Assert.False(Assert.Single(result.CameraAttention, row => row.CameraId == missing.CameraId).IsPlaced);
        Assert.DoesNotContain(result.CameraAttention, row => row.CameraId == recorded.CameraId);
        Assert.Contains(result.Cameras, row => row.CameraId == recorded.CameraId && row.HealthStatus == "ONLINE");
        Assert.Equal(4, result.Cameras.Length);
        Assert.Equal("INACTIVE", Assert.Single(result.Cameras, row => row.CameraId == inactiveRecorded.CameraId).Status);
    }

    [Fact]
    public async Task CameraPreviewIncludesOnlineSourcesAndCapsRowsWithoutCappingTotals()
    {
        var (store, floor, _) = Seed();
        for (var i = 0; i < 10; i++) {
            var camera = new Camera { CameraId = Guid.NewGuid(), FloorId = floor, Code = $"CAM-{i:D2}",
                Status = i < 8 ? "ACTIVE" : "INACTIVE", HealthStatus = "ONLINE", LastSeenAt = Now };
            store.Values.AddRange([camera, new CameraConnection { CameraId = camera.CameraId, SourceType = "LIVE", IsEnabled = true }]);
        }
        var result = await Service(store).Get(default);
        Assert.Equal(new DashboardCameraSummary(8, 8, 0, 0, 0, 2), result.CameraSummary);
        Assert.Equal(6, result.Cameras.Length);
        Assert.All(result.Cameras, row => Assert.Equal("ACTIVE", row.Status));
        Assert.Empty(result.CameraAttention);
    }

    [Fact]
    public async Task MissingStoreOrUnavailableSchemaFailsInsteadOfReturningSuccessfulZeros()
    {
        await Assert.ThrowsAsync<AppError>(() => Service(new()).Get(default));
        var (store, _, _) = Seed();
        await Assert.ThrowsAsync<AppError>(() => Service(store, ready: false).Get(default));
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("ADMIN", HttpStatusCode.Forbidden)]
    [InlineData("OPERATOR", HttpStatusCode.Forbidden)]
    [InlineData("STAFF", HttpStatusCode.Forbidden)]
    [InlineData("MANAGER", HttpStatusCode.OK)]
    public async Task HttpEndpointIsManagerOnlyNoStoreAndHasNoWriteAction(string? role, HttpStatusCode expected)
    {
        var (store, _, _) = Seed();
        await using var baseFactory = new SetupOverviewTests.Factory(store);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => {
            services.RemoveAll<IClock>(); services.AddSingleton<IClock, Clock>();
            services.RemoveAll<ITaskSchema>(); services.AddSingleton<ITaskSchema>(new Schema());
        }));
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);
        using var response = await client.GetAsync("/api/manager/dashboard");
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK) {
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(Now, (await response.Content.ReadFromJsonAsync<ManagerDashboardView>())!.AsOf);
            using var write = await client.PostAsJsonAsync("/api/manager/dashboard", new { });
            Assert.Equal(HttpStatusCode.MethodNotAllowed, write.StatusCode);
        }
        Assert.Empty(store.Values.OfType<AuditLog>());
    }
}
