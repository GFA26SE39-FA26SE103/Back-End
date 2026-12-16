using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Realtime;
using Xunit;

namespace Supermarket.Tests;

public sealed class OperationsHubTests
{
    [Fact]
    public async Task CameraSubscriptionsAreAuthorizedAndCannotBeChosenByManagers()
    {
        var manager = new Store("MANAGER");
        var managerHub = new OperationsHub(manager, new PasswordRecoveryOptions()) {
            Context = new Caller(manager.User.UserId, "MANAGER", manager.User.PasswordHash), Groups = new Groups() };
        await Assert.ThrowsAsync<HubException>(() => managerHub.WatchCamera(manager.Camera.CameraId));
        var store = new Store("OPERATOR"); var groups = new Groups();
        var hub = new OperationsHub(store, new PasswordRecoveryOptions()) {
            Context = new Caller(store.User.UserId, "OPERATOR", store.User.PasswordHash), Groups = groups };
        await hub.WatchCamera(store.Camera.CameraId);
        Assert.Contains(OperationsHub.CameraGroup(store.Camera.CameraId), groups.Joined);
        await Assert.ThrowsAsync<HubException>(() => hub.WatchCamera(Guid.NewGuid()));
        await hub.UnwatchCamera(store.Camera.CameraId);
    }

    [Fact]
    public void OnlyApplicationRolesAreAuthorizedAndClientsCannotChooseGroups()
    {
        var auth = Assert.Single(typeof(OperationsHub).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>());
        Assert.Equal("ADMIN,OPERATOR,MANAGER,STAFF", auth.Roles);
        Assert.Null(typeof(OperationsHub).GetMethod("JoinGroup"));
    }

    [Theory]
    [InlineData("ADMIN", false)]
    [InlineData("OPERATOR", true)]
    [InlineData("MANAGER", true)]
    [InlineData("STAFF", false)]
    public async Task TaskSubscriptionIsAssignedByTheServer(string role, bool receivesTasks)
    {
        var store = new Store(role);
        var context = new Caller(store.User.UserId, role, store.User.PasswordHash);
        var groups = new Groups();
        var hub = new OperationsHub(store, new PasswordRecoveryOptions { Enabled = true }) { Context = context, Groups = groups };
        await hub.OnConnectedAsync();
        Assert.Equal(receivesTasks, groups.Joined.Contains(OperationsHub.TasksGroup));
        Assert.Equal(role != "STAFF", groups.Joined.Contains(OperationsHub.EventsGroup));
        Assert.Equal(role == "ADMIN", groups.Joined.Contains("operations:health"));
        Assert.Equal(role == "MANAGER", groups.Joined.Contains("operations:workforce"));
        if (role == "STAFF")
        {
            Assert.Empty(groups.Joined);
            await Assert.ThrowsAsync<HubException>(() => hub.WatchCamera(store.Camera.CameraId));
        }
        Assert.False(context.Aborted);
        store.User.Status = "INACTIVE";
        await Assert.ThrowsAsync<HubException>(() => hub.Ping());
        Assert.True(context.Aborted);
    }

    [Fact]
    public async Task ServerGuardRevokesWithoutAnyClientHeartbeatAndBoundsConnectionCount()
    {
        var store = new Store("OPERATOR");
        using var services = new ServiceCollection().AddSingleton<ISetupStore>(store)
            .AddSingleton(new PasswordRecoveryOptions { Enabled = true }).BuildServiceProvider();
        using var guard = new RealtimeSessionGuard(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RealtimeOptions { MaxConnections = 1 }), NullLogger<RealtimeSessionGuard>.Instance);
        var caller = new Caller(store.User.UserId, "OPERATOR", store.User.PasswordHash);
        Assert.True(guard.TryTrack(caller));
        Assert.False(guard.TryTrack(new Caller(Guid.NewGuid(), "OPERATOR", "other")));
        store.User.Status = "INACTIVE";
        await guard.CheckNow(default);
        Assert.True(caller.Aborted);
    }

    [Fact]
    public async Task CredentialChangeAbortsTheOldConnection()
    {
        var store = new Store("OPERATOR");
        var context = new Caller(store.User.UserId, "OPERATOR", store.User.PasswordHash);
        var hub = new OperationsHub(store, new PasswordRecoveryOptions { Enabled = true }) { Context = context, Groups = new Groups() };
        await hub.OnConnectedAsync();
        store.User.PasswordHash = "changed";
        await Assert.ThrowsAsync<HubException>(() => hub.Ping());
        Assert.True(context.Aborted);
    }

    private sealed class Caller(Guid userId, string role, string hash) : HubCallerContext
    {
        public bool Aborted;
        public override string ConnectionId => userId.ToString();
        public override string UserIdentifier => userId.ToString();
        public override ClaimsPrincipal User { get; } = new(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Role, role),
            new Claim("credential_stamp", PasswordCredentialStamp.FromHash(hash))], "test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }
    private sealed class Groups : IGroupManager
    {
        public List<string> Joined { get; } = [];
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken ct = default) { Joined.Add(groupName); return Task.CompletedTask; }
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken ct = default) => Task.CompletedTask;
    }
    private sealed class Store : ISetupStore
    {
        private readonly Role role;
        public UserAccount User { get; }
        public Camera Camera { get; } = new() { CameraId = Guid.NewGuid(), Status = "ACTIVE" };
        public Store(string name)
        {
            role = new Role { RoleId = Guid.NewGuid(), Name = name };
            User = new UserAccount { UserId = Guid.NewGuid(), RoleId = role.RoleId, Status = "ACTIVE", PasswordHash = "test-hash" };
        }
        public Task<T?> Find<T>(Guid id, CancellationToken ct = default) where T : Entity, new() =>
            Task.FromResult((id == User.UserId ? User as T : id == role.RoleId ? role as T : id == Camera.CameraId ? Camera as T : null));
        public Task<List<T>> List<T>(Expression<Func<T, bool>>? filter = null, CancellationToken ct = default) where T : Entity, new() => throw new NotSupportedException();
        public Task Add<T>(T entity, CancellationToken ct = default) where T : Entity, new() => throw new NotSupportedException();
        public Task Update<T>(T entity, CancellationToken ct = default) where T : Entity, new() => throw new NotSupportedException();
        public Task Remove<T>(T entity, CancellationToken ct = default) where T : Entity, new() => throw new NotSupportedException();
        public Task<T> Transaction<T>(Func<Task<T>> work, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
