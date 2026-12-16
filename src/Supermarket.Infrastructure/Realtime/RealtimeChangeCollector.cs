using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Supermarket.Application;
using Db = Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Infrastructure.Realtime;

public static class RealtimeChangeCollector
{
    public static RealtimeChanges Capture(Db.AppDbContext db)
    {
        var tasks = false;
        var events = false;
        var incidents = false;
        var users = new HashSet<Guid>();
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            if (entry.Entity is Db.Task or Db.TaskOffer or Db.TaskEvidence or Db.TaskAssignmentHistory) tasks = true;
            if (entry.Entity is Db.OperationalEvent ev && entry.State == EntityState.Modified
                && !OperationalEventEvidence.Read(entry.OriginalValues.GetValue<string?>(nameof(ev.MetadataJson)))
                    .SequenceEqual(OperationalEventEvidence.Read(ev.MetadataJson))) { tasks = true; events = true; }
            if (entry.Entity is Db.OperationalEvent && (entry.State != EntityState.Modified
                || entry.Property(nameof(Db.OperationalEvent.Status)).IsModified
                || entry.Property(nameof(Db.OperationalEvent.Priority)).IsModified
                || entry.Property(nameof(Db.OperationalEvent.ClearedAt)).IsModified)) events = true;
            if (entry.Entity is Db.Incident or Db.IncidentDetection) incidents = true;
            if (entry.Entity is Db.NotificationRecipient recipient && recipient.DeliveryChannel == "IN_APP") users.Add(recipient.UserId);
        }
        return new(tasks, users.ToArray(), events, incidents);
    }

    // Delivery failure must never turn an already committed command into an HTTP failure.
    // No durable socket outbox in Phase 1: reconnect + periodic REST reconciliation recover missed invalidations.
    public static async Task PublishSafely(IRealtimePublisher? publisher, RealtimeChanges changes, ILogger? log = null)
    {
        if (publisher is null || !changes.TasksChanged && !changes.EventsChanged && !changes.IncidentsChanged && changes.NotificationUsers.Length == 0) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await publisher.Publish(changes, timeout.Token); }
        catch (Exception error) { log?.LogWarning("Realtime invalidation failed after commit ({ErrorType}); clients will reconcile.", error.GetType().Name); }
    }
}
