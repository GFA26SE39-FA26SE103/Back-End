using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;

namespace Supermarket.Infrastructure.Realtime;

public sealed class RealtimeOptions
{
    public int RevalidateSeconds { get; set; } = 30;
    public int MaxConnections { get; set; } = 512;
    public int RuntimeIntervalMs { get; set; } = 1000;
    public int RuntimeQueueCapacity { get; set; } = 256;
}

/// <summary>Bounded, server-owned revocation checks. Clients cannot keep revoked sessions alive by skipping Ping.</summary>
public sealed class RealtimeSessionGuard(IServiceScopeFactory scopes, IOptions<RealtimeOptions> options, ILogger<RealtimeSessionGuard> log) : BackgroundService
{
    private readonly Dictionary<string, HubCallerContext> sessions = [];
    private readonly object gate = new();

    public bool TryTrack(HubCallerContext context)
    {
        lock (gate)
        {
            if (sessions.Count >= options.Value.MaxConnections || context.ConnectionAborted.IsCancellationRequested) return false;
            sessions[context.ConnectionId] = context;
            return true;
        }
    }
    public void Remove(string id) { lock (gate) sessions.Remove(id); }

    public Guid[] ActiveStaffUsers()
    {
        lock (gate) return sessions.Values.Where(c => c.User?.IsInRole("STAFF") == true && !c.ConnectionAborted.IsCancellationRequested)
            .Select(c => Guid.TryParse(c.UserIdentifier, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
    }

    public static async Task<bool> Authorized(ISetupStore store, PasswordRecoveryOptions recovery, ClaimsPrincipal? principal, CancellationToken ct)
    {
        var id = principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = Guid.TryParse(id, out var userId) ? await store.Find<UserAccount>(userId, ct) : null;
        if (user?.Status != "ACTIVE" || AccountOnboarding.IsTemporary(user.PasswordHash)) return false;
        var role = await store.Find<Role>(user.RoleId, ct);
        var roleName = principal?.FindFirstValue(ClaimTypes.Role);
        if (roleName is not ("ADMIN" or "OPERATOR" or "MANAGER" or "STAFF") || role?.Name != roleName) return false;
        var stamp = principal?.FindFirstValue("credential_stamp");
        return stamp is not null ? PasswordCredentialStamp.Matches(stamp, user.PasswordHash) : !recovery.Enabled;
    }

    public async Task CheckNow(CancellationToken ct)
    {
        HubCallerContext[] snapshot;
        lock (gate) snapshot = sessions.Values.ToArray();
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISetupStore>();
        var recovery = scope.ServiceProvider.GetRequiredService<PasswordRecoveryOptions>();
        foreach (var group in snapshot.GroupBy(c => (c.UserIdentifier, Role: c.User?.FindFirstValue(ClaimTypes.Role), Stamp: c.User?.FindFirstValue("credential_stamp"))))
        {
            bool authorized;
            try { authorized = await Authorized(store, recovery, group.First().User, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { log.LogWarning("Realtime session revalidation failed ({ErrorType}).", error.GetType().Name); authorized = false; }
            foreach (var context in group)
                if (!authorized || context.ConnectionAborted.IsCancellationRequested) { Remove(context.ConnectionId); context.Abort(); }
        }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.RevalidateSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(options.Value.RevalidateSeconds));
            try { await CheckNow(budget.Token); }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // Cannot confirm authorization within the budget: fail closed, then reconnect normally.
                HubCallerContext[] stale;
                lock (gate) { stale = sessions.Values.ToArray(); sessions.Clear(); }
                foreach (var context in stale) context.Abort();
            }
        }
    }
}
