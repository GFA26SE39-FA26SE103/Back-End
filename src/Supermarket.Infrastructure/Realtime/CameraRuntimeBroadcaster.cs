using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Supermarket.Application;

namespace Supermarket.Infrastructure.Realtime;

public sealed class CameraInvalidationBuffer(int capacity) : ICameraRuntimeUpdates
{
    private readonly Channel<Guid> pending = Channel.CreateBounded<Guid>(new BoundedChannelOptions(capacity) {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    public void Changed(Guid cameraId) { if (cameraId != Guid.Empty) pending.Writer.TryWrite(cameraId); }
    public Guid[] Drain()
    {
        var unique = new HashSet<Guid>();
        for (var i = 0; i < capacity && pending.Reader.TryRead(out var id); i++) unique.Add(id);
        return unique.ToArray();
    }
}

/// <summary>Coalesced camera and admin-health hints; never transports frames or changes inference/owner leases.</summary>
public sealed class CameraRuntimeBroadcaster(IHubContext<OperationsHub> hub, IOptions<RealtimeOptions> options, ILogger<CameraRuntimeBroadcaster> log)
    : BackgroundService, ICameraRuntimeUpdates, IHealthUpdates
{
    private readonly CameraInvalidationBuffer buffer = new(options.Value.RuntimeQueueCapacity);
    private readonly HealthInvalidationSignal health = new();
    public void Changed(Guid cameraId) => buffer.Changed(cameraId);
    void IHealthUpdates.Changed() => health.Changed();
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.RuntimeIntervalMs));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(2));
            if (health.Take())
            {
                try {
                    await hub.Clients.Group(OperationsHub.HealthGroup).SendAsync("HealthChanged", budget.Token);
                    await hub.Clients.Group(OperationsHub.ManagerGroup).SendAsync("ManagerChanged", budget.Token);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error) { log.LogWarning("Health invalidation failed ({ErrorType}); REST reconciliation remains active.", error.GetType().Name); }
            }
            foreach (var id in buffer.Drain())
            {
                try { await hub.Clients.Group(OperationsHub.CameraGroup(id)).SendAsync("CameraRuntimeChanged", id, budget.Token); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error) { log.LogWarning("Runtime invalidation failed ({ErrorType}); REST reconciliation remains active.", error.GetType().Name); break; }
            }
        }
    }
}

/// <summary>One dirty bit, regardless of camera count or probe frequency.</summary>
public sealed class HealthInvalidationSignal : IHealthUpdates
{
    private int pending;
    public void Changed() => Interlocked.Exchange(ref pending, 1);
    public bool Take() => Interlocked.Exchange(ref pending, 0) != 0;
}
