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

/// <summary>Coalesced camera-scoped hints only; does not move frames, inference or owner leases to SignalR.</summary>
public sealed class CameraRuntimeBroadcaster(IHubContext<OperationsHub> hub, IOptions<RealtimeOptions> options, ILogger<CameraRuntimeBroadcaster> log)
    : BackgroundService, ICameraRuntimeUpdates
{
    private readonly CameraInvalidationBuffer buffer = new(options.Value.RuntimeQueueCapacity);
    public void Changed(Guid cameraId) => buffer.Changed(cameraId);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.Value.RuntimeIntervalMs));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(2));
            foreach (var id in buffer.Drain())
            {
                try { await hub.Clients.Group(OperationsHub.CameraGroup(id)).SendAsync("CameraRuntimeChanged", id, budget.Token); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error) { log.LogWarning("Runtime invalidation failed ({ErrorType}); REST reconciliation remains active.", error.GetType().Name); break; }
            }
        }
    }
}
