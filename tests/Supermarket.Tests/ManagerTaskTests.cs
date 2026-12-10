using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

public sealed class ManagerTaskTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ManagerReadsSourceTimelineAndOnlyThisTasksAssignmentHistoryWithoutMutations()
    {
        var (store, task) = Seed();
        task.IncidentId = Guid.NewGuid(); task.OriginType = TaskOrigin.Incident;
        task.VerifiedAt = Now.AddMinutes(-1); task.Status = WorkTaskStatus.Verified;
        var staff = new UserAccount { UserId = Guid.NewGuid(), FullName = "Previous Staff" };
        store.Values.Add(staff);
        store.Values.Add(new TaskAssignmentHistory { TaskAssignmentId = Guid.NewGuid(), TaskId = task.TaskId, StaffUserId = staff.UserId,
            AssignedAt = DateTime.SpecifyKind(Now.AddMinutes(-30), DateTimeKind.Unspecified), EndedAt = Now.AddMinutes(-20), Reason = "REJECTED_TWICE" });
        store.Values.Add(new TaskAssignmentHistory { TaskAssignmentId = Guid.NewGuid(), TaskId = Guid.NewGuid(), StaffUserId = staff.UserId });
        var before = store.Values.Count;
        await using var factory = Factory(store);
        using var client = Client(factory, "MANAGER");
        using var response = await client.GetAsync($"/api/manager/tasks/{task.TaskId}");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = (await response.Content.ReadFromJsonAsync<ManagerTaskView>())!;
        Assert.Equal(task.TaskId, result.Task.TaskId);
        Assert.Equal(task.IncidentId, result.IncidentId);
        Assert.Equal(task.VerifiedAt, result.VerifiedAt);
        Assert.Equal(Now, result.AsOf);
        var assignment = Assert.Single(result.AssignmentHistory);
        Assert.Equal("Previous Staff", assignment.StaffName);
        Assert.Equal(DateTimeKind.Utc, assignment.AssignedAt.Kind);
        Assert.Equal("REJECTED_TWICE", assignment.Reason);
        Assert.Equal(before, store.Values.Count);
        Assert.Empty(store.Values.OfType<AuditLog>());
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("STAFF", HttpStatusCode.Forbidden)]
    [InlineData("OPERATOR", HttpStatusCode.Forbidden)]
    [InlineData("ADMIN", HttpStatusCode.Forbidden)]
    public async Task ManagerOversightRouteRequiresManager(string? role, HttpStatusCode expected)
    {
        var (store, task) = Seed();
        await using var factory = Factory(store);
        using var client = Client(factory, role);
        Assert.Equal(expected, (await client.GetAsync($"/api/manager/tasks/{task.TaskId}")).StatusCode);
        Assert.Equal(expected, (await client.GetAsync("/api/manager/tasks")).StatusCode);
    }

    [Fact]
    public async Task ListDefaultsToActiveStoreTasksAndPaginatesWithoutChangingRecords()
    {
        var (store, task) = Seed();
        var latest = new WorkTask { TaskId = Guid.NewGuid(), ZoneId = task.ZoneId, Title = "Help checkout", Status = WorkTaskStatus.Offered,
            OriginType = TaskOrigin.Manual, CreatedAt = Now, UpdatedAt = Now };
        var verified = new WorkTask { TaskId = Guid.NewGuid(), ZoneId = task.ZoneId, Title = "Finished work", Status = WorkTaskStatus.Verified,
            OriginType = TaskOrigin.Manual, CreatedAt = Now.AddMinutes(-2), VerifiedAt = Now.AddMinutes(-1) };
        var foreignFloor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = Guid.NewGuid() };
        var foreignZone = new Zone { ZoneId = Guid.NewGuid(), FloorId = foreignFloor.FloorId, Name = "Other store" };
        store.Values.AddRange([latest, verified, foreignFloor, foreignZone,
            new WorkTask { TaskId = Guid.NewGuid(), ZoneId = foreignZone.ZoneId, Title = "Private", Status = WorkTaskStatus.Offered, CreatedAt = Now.AddMinutes(1) }]);
        var before = store.Values.Count;
        await using var factory = Factory(store);
        using var client = Client(factory, "MANAGER");
        using var response = await client.GetAsync("/api/manager/tasks?pageSize=1");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var first = (await response.Content.ReadFromJsonAsync<ManagerTaskPage>())!;
        Assert.Equal(2, first.Total);
        Assert.Equal(Now, first.AsOf);
        Assert.Equal(latest.TaskId, Assert.Single(first.Items).Task.TaskId);
        Assert.Equal(task.ZoneId, Assert.Single(first.Zones).ZoneId);
        var second = (await client.GetFromJsonAsync<ManagerTaskPage>("/api/manager/tasks?pageSize=1&page=2"))!;
        Assert.Equal(task.TaskId, Assert.Single(second.Items).Task.TaskId);
        var all = (await client.GetFromJsonAsync<ManagerTaskPage>("/api/manager/tasks?status=ALL"))!;
        Assert.Equal(3, all.Total);
        Assert.Equal(verified.VerifiedAt, all.Items.Single(item => item.Task.TaskId == verified.TaskId).VerifiedAt);
        var ended = (await client.GetFromJsonAsync<ManagerTaskPage>("/api/manager/tasks?status=VERIFIED"))!;
        Assert.Equal(verified.TaskId, Assert.Single(ended.Items).Task.TaskId);
        Assert.Equal(before, store.Values.Count);
        Assert.Empty(store.Values.OfType<AuditLog>());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/manager/tasks?zoneId={foreignZone.ZoneId}")).StatusCode);
    }

    [Fact]
    public async Task SearchAndZoneFiltersApplyBeforeTotalsAndPaging()
    {
        var (store, task) = Seed();
        var zone = new Zone { ZoneId = Guid.NewGuid(), FloorId = store.Values.OfType<Floor>().Single().FloorId, Name = "Aisle" };
        store.Values.AddRange([zone, new WorkTask { TaskId = Guid.NewGuid(), ZoneId = zone.ZoneId, Title = "Clear aisle", Status = WorkTaskStatus.Offered }]);
        await using var factory = Factory(store);
        using var client = Client(factory, "MANAGER");
        var result = (await client.GetFromJsonAsync<ManagerTaskPage>($"/api/manager/tasks?search=CLEAR&zoneId={task.ZoneId}"))!;
        Assert.Equal(1, result.Total);
        Assert.Equal(task.TaskId, Assert.Single(result.Items).Task.TaskId);
        Assert.Equal(2, result.Zones.Length);
        var empty = (await client.GetFromJsonAsync<ManagerTaskPage>("/api/manager/tasks?search=nothing"))!;
        Assert.Empty(empty.Items);
        Assert.Equal(0, empty.Total);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("page=100001")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("status=BOGUS")]
    public async Task InvalidListFiltersAreRejected(string query)
    {
        var (store, _) = Seed();
        await using var factory = Factory(store);
        using var client = Client(factory, "MANAGER");
        using var response = await client.GetAsync("/api/manager/tasks?" + query);
        Assert.InRange((int)response.StatusCode, 400, 499);
    }

    [Fact]
    public async Task ManagerCannotAssignStartSubmitVerifyOrRejectWhileReadingTask()
    {
        var (store, task) = Seed();
        await using var factory = Factory(store);
        using var client = Client(factory, "MANAGER");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/manager/tasks/{task.TaskId}")).StatusCode);
        foreach (var action in new[] { "assign", "start", "submit", "verify", "reject" })
        {
            using var response = await client.PostAsJsonAsync($"/api/tasks/{task.TaskId}/{action}", new { });
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        Assert.Empty(store.Values.OfType<AuditLog>());
        Assert.Equal(WorkTaskStatus.InProgress, task.Status);
    }

    [Fact]
    public async Task MissingAndOtherStoreTasksAreNotExposed()
    {
        var (store, task) = Seed();
        await using var factory = Factory(store);
        using var client = Client(factory, "MANAGER");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/manager/tasks/{Guid.NewGuid()}")).StatusCode);
        store.Values.OfType<Floor>().Single().SupermarketId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/manager/tasks/{task.TaskId}")).StatusCode);
    }

    private static (MonitoringSetupTests.MemoryStore Store, WorkTask Task) Seed()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var market = new Domain.Supermarket { SupermarketId = Guid.NewGuid() };
        var floor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = market.SupermarketId };
        var zone = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId, Name = "Checkout" };
        var task = new WorkTask { TaskId = Guid.NewGuid(), ZoneId = zone.ZoneId, Title = "Clear queue", OriginType = TaskOrigin.Manual,
            Status = WorkTaskStatus.InProgress, CreatedAt = Now.AddHours(-1), UpdatedAt = Now };
        store.Values.AddRange([market, floor, zone, task]);
        return (store, task);
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory(MonitoringSetupTests.MemoryStore store) =>
        new SetupOverviewTests.Factory(store).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ITaskSchema>(); services.AddSingleton<ITaskSchema>(new Schema());
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(new StaffTaskTests.Clock { UtcNow = Now });
        }));
    private static HttpClient Client(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, string? role)
    {
        var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return client;
    }
    private sealed class Schema : ITaskSchema { public Task<bool> Ready(CancellationToken ct) => Task.FromResult(true); }
}
