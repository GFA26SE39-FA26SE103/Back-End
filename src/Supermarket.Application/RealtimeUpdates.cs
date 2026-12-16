namespace Supermarket.Application;

/// <summary>Invalidations only: REST remains authoritative. No task or notification content is broadcast.</summary>
public sealed record RealtimeChanges(bool TasksChanged, Guid[] NotificationUsers);

public interface IRealtimePublisher
{
    Task Publish(RealtimeChanges changes, CancellationToken ct);
}
