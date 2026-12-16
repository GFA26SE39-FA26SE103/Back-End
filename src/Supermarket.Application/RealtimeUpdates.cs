namespace Supermarket.Application;

/// <summary>Invalidations only: REST remains authoritative. No task or notification content is broadcast.</summary>
public sealed record RealtimeChanges(bool TasksChanged, Guid[] NotificationUsers, bool EventsChanged = false,
    bool IncidentsChanged = false, bool HealthChanged = false, bool WorkforceChanged = false);

/// <summary>Bounded, non-blocking snapshot invalidation; no health content leaves the application boundary.</summary>
public interface IHealthUpdates
{
    void Changed();
}

public interface ICameraRuntimeUpdates
{
    void Changed(Guid cameraId);
}

public interface IRealtimePublisher
{
    Task Publish(RealtimeChanges changes, CancellationToken ct);
}
