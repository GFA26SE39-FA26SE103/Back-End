using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Supermarket.Application;

namespace Supermarket.Infrastructure.Realtime;

/// <summary>Server-owned subscriptions only. All mutations and snapshots stay in the existing REST API.</summary>
[Authorize(Roles = "ADMIN,OPERATOR,MANAGER")]
public sealed class OperationsHub(ISetupStore store, PasswordRecoveryOptions recovery, RealtimeSessionGuard? guard = null) : Hub
{
    public const string Path = "/hubs/operations";
    public const string TasksGroup = "operations:tasks";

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
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        guard?.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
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

public sealed class SignalRRealtimePublisher(IHubContext<OperationsHub> hub) : IRealtimePublisher
{
    public async Task Publish(RealtimeChanges changes, CancellationToken ct)
    {
        if (changes.TasksChanged) await hub.Clients.Group(OperationsHub.TasksGroup).SendAsync("TasksChanged", ct);
        // Bound each fan-out call. Per-user identity comes from JWT, never a client-selected group.
        foreach (var users in changes.NotificationUsers.Distinct().Chunk(100))
            await hub.Clients.Users(users.Select(id => id.ToString()).ToArray()).SendAsync("NotificationsChanged", ct);
    }
}
