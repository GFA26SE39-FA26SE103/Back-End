using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Supermarket.Application;
using Supermarket.Domain;

namespace Supermarket.Infrastructure.Realtime;

/// <summary>Server-owned subscriptions only. All mutations and snapshots stay in the existing REST API.</summary>
[Authorize(Roles = "ADMIN,OPERATOR,MANAGER,STAFF")]
public sealed class OperationsHub(ISetupStore store, PasswordRecoveryOptions recovery, RealtimeSessionGuard? guard = null) : Hub
{
    public const string Path = "/hubs/operations";
    public const string TasksGroup = "operations:tasks";
    public const string EventsGroup = "operations:events";
    public const string HealthGroup = "operations:health";
    public const string WorkforceGroup = "operations:workforce";
    public const string ManagerGroup = "operations:manager";
    public static string CameraGroup(Guid cameraId) => $"operations:camera:{cameraId:D}";

    public override async Task OnConnectedAsync()
    {
        await Ping();
        if (guard is not null && !guard.TryTrack(Context))
        {
            Context.Abort();
            throw new HubException("Realtime connection capacity reached. Use REST fallback.");
        }
        if (Context.User!.IsInRole("OPERATOR") || Context.User.IsInRole("MANAGER"))
            await Groups.AddToGroupAsync(Context.ConnectionId, TasksGroup, Context.ConnectionAborted);
        if (!Context.User.IsInRole("STAFF"))
            await Groups.AddToGroupAsync(Context.ConnectionId, EventsGroup, Context.ConnectionAborted);
        if (Context.User.IsInRole("ADMIN"))
            await Groups.AddToGroupAsync(Context.ConnectionId, HealthGroup, Context.ConnectionAborted);
        if (Context.User.IsInRole("MANAGER"))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, WorkforceGroup, Context.ConnectionAborted);
            await Groups.AddToGroupAsync(Context.ConnectionId, ManagerGroup, Context.ConnectionAborted);
        }
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        guard?.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    public async Task WatchCamera(Guid cameraId)
    {
        await Ping();
        if (!Context.User!.IsInRole("ADMIN") && !Context.User.IsInRole("OPERATOR")) throw new HubException("Camera access is required.");
        if (cameraId == Guid.Empty || await store.Find<Camera>(cameraId, Context.ConnectionAborted) is null) throw new HubException("Camera is unavailable.");
        var watched = Context.Items.TryGetValue("camera-subscriptions", out var value) ? (HashSet<Guid>)value! : [];
        if (watched.Count >= 16 && !watched.Contains(cameraId)) throw new HubException("Camera subscription limit reached.");
        Context.Items["camera-subscriptions"] = watched;
        await Groups.AddToGroupAsync(Context.ConnectionId, CameraGroup(cameraId), Context.ConnectionAborted);
        watched.Add(cameraId);
    }

    public async Task UnwatchCamera(Guid cameraId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, CameraGroup(cameraId), Context.ConnectionAborted);
        if (Context.Items.TryGetValue("camera-subscriptions", out var value)) ((HashSet<Guid>)value!).Remove(cameraId);
    }

    // Client heartbeat supplements the independent server-owned session guard.
    public async Task Ping()
    {
        if (!await RealtimeSessionGuard.Authorized(store, recovery, Context.User, Context.ConnectionAborted))
        {
            Context.Abort();
            throw new HubException("Session is no longer authorized.");
        }
    }
}

public sealed class SignalRRealtimePublisher(IHubContext<OperationsHub> hub, IHealthUpdates? health = null,
    ReadModelRevision? revision = null, RealtimeSessionGuard? sessions = null) : IRealtimePublisher
{
    public async Task Publish(RealtimeChanges changes, CancellationToken ct)
    {
        var managerChanged = changes.TasksChanged || changes.EventsChanged || changes.IncidentsChanged || changes.WorkforceChanged || changes.ConfigChanged;
        // Change the cache generation before telling readers to refetch; socket failure cannot undo it.
        if (managerChanged) revision?.Changed();
        if (changes.HealthChanged) health?.Changed();
        if (managerChanged) await hub.Clients.Group(OperationsHub.ManagerGroup).SendAsync("ManagerChanged", ct);
        if (changes.RecommendationsChanged) await hub.Clients.Group(OperationsHub.ManagerGroup).SendAsync("RecommendationsChanged", ct);
        if (changes.ConfigChanged) await hub.Clients.Group(OperationsHub.HealthGroup).SendAsync("ConfigChanged", ct);
        if (changes.WorkforceChanged) await hub.Clients.Group(OperationsHub.WorkforceGroup).SendAsync("WorkforceChanged", ct);
        if (changes.TasksChanged) await hub.Clients.Group(OperationsHub.TasksGroup).SendAsync("TasksChanged", ct);
        if (changes.EventsChanged) await hub.Clients.Group(OperationsHub.EventsGroup).SendAsync("EventsChanged", ct);
        if (changes.IncidentsChanged) await hub.Clients.Group(OperationsHub.EventsGroup).SendAsync("IncidentsChanged", ct);
        // Bound each fan-out call. Per-user identity comes from JWT, never a client-selected group.
        foreach (var users in changes.NotificationUsers.Distinct().Chunk(100))
            await hub.Clients.Users(users.Select(id => id.ToString()).ToArray()).SendAsync("NotificationsChanged", ct);
        var affectedStaff = (changes.StaffUsers ?? []).Concat(changes.StaffPoolChanged ? sessions?.ActiveStaffUsers() ?? [] : []);
        foreach (var users in affectedStaff.Where(id => id != Guid.Empty).Distinct().Chunk(100))
            await hub.Clients.Users(users.Select(id => id.ToString()).ToArray()).SendAsync("StaffChanged", ct);
    }
}
