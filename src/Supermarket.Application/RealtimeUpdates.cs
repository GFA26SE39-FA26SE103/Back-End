namespace Supermarket.Application;

/// <summary>Invalidations only: REST remains authoritative. No task or notification content is broadcast.</summary>
public sealed record RealtimeChanges(bool TasksChanged, Guid[] NotificationUsers, bool EventsChanged = false,
    bool IncidentsChanged = false, bool HealthChanged = false, bool WorkforceChanged = false,
    Guid[]? StaffUsers = null, bool StaffPoolChanged = false, bool RecommendationsChanged = false, bool ConfigChanged = false);

/// <summary>Process-local cache generation. Single-instance realtime rollout; old entries expire normally.</summary>
public sealed class ReadModelRevision
{
    private readonly Guid epoch = Guid.NewGuid();
    private long revision;
    public long Current => Interlocked.Read(ref revision);
    public string CacheKey => $"{epoch:N}:{Current}";
    public void Changed() => Interlocked.Increment(ref revision);
}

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
