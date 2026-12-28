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
        var health = false;
        var workforce = false;
        var config = false;
        var recommendations = false;
        var staffPool = false;
        var staff = new HashSet<Guid>();
        var users = new HashSet<Guid>();
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            if (entry.Entity is Db.Task or Db.TaskOffer or Db.TaskEvidence or Db.TaskAssignmentHistory) tasks = true;
            if (entry.Entity is Db.Task task)
            {
                if (task.CurrentAssigneeUserId is { } assignee) staff.Add(assignee);
                if (entry.State != EntityState.Added && entry.OriginalValues.GetValue<Guid?>(nameof(task.CurrentAssigneeUserId)) is { } previous)
                    staff.Add(previous);
            }
            if (entry.Entity is Db.TaskOffer offer) staff.Add(offer.StaffUserId);
            if (entry.Entity is Db.TaskAssignmentHistory assignment) staff.Add(assignment.StaffUserId);
            if (entry.Entity is Db.TaskEvidence evidence) staff.Add(evidence.SubmittedByUserId);
            if (entry.Entity is Db.ShiftAssignment shift)
            {
                staff.Add(shift.UserId);
                if (entry.State != EntityState.Added) staff.Add(entry.OriginalValues.GetValue<Guid>(nameof(shift.UserId)));
            }
            if (entry.Entity is Db.StaffUnavailability leave) staff.Add(leave.UserId);
            if (entry.Entity is Db.UserAccount account) staff.Add(account.UserId);
            if (entry.Entity is Db.ShiftSwapRequest swap)
            {
                staff.Add(swap.RequestedByUserId);
                if (swap.TargetUserId is { } target) staff.Add(target);
            }
            if (entry.Entity is Db.Shift or Db.StaffZoneAssignment) staffPool = true;
            if (entry.Entity is Db.Recommendation) recommendations = true;
            if (entry.Entity is Db.MonitoringConfiguration or Db.MonitoringRule or Db.OperationalEventType or Db.IncidentType
                or Db.TaskType or Db.Slapolicy or Db.SlapolicyAction or Db.SystemSetting or Db.StaffSpecialty
                or Db.CameraZoneMapping or Db.CameraCheckoutMapping or Db.CameraConnection or Db.Camera
                or Db.IncidentTypeTaskType or Db.OperationalEventTypeTaskType or Db.ObstructionObject)
                config = entry.Entity is not Db.Camera || entry.State != EntityState.Modified
                    || entry.Property(nameof(Db.Camera.Status)).IsModified || entry.Property(nameof(Db.Camera.Name)).IsModified
                    || entry.Property(nameof(Db.Camera.FloorId)).IsModified || config;
            if (entry.Entity is Db.OperationalEvent ev && entry.State == EntityState.Modified
                && !OperationalEventEvidence.Read(entry.OriginalValues.GetValue<string?>(nameof(ev.MetadataJson)))
                    .SequenceEqual(OperationalEventEvidence.Read(ev.MetadataJson))) { tasks = true; events = true; }
            if (entry.Entity is Db.OperationalEvent && (entry.State != EntityState.Modified
                || entry.Property(nameof(Db.OperationalEvent.Status)).IsModified
                || entry.Property(nameof(Db.OperationalEvent.Priority)).IsModified
                || entry.Property(nameof(Db.OperationalEvent.ClearedAt)).IsModified)) events = true;
            if (entry.Entity is Db.Incident or Db.IncidentDetection) incidents = true;
            if (entry.Entity is Db.Camera or Db.CameraConnection or Db.CameraHealthEvent) health = true;
            if (entry.Entity is Db.StaffingRequirement) workforce = true;
            if (entry.Entity is Db.Shift or Db.ShiftAssignment or Db.StaffZoneAssignment or Db.StaffUnavailability or Db.ShiftSwapRequest)
                workforce = true;
            if (entry.Entity is Db.Zone && (entry.State != EntityState.Modified
                || entry.Property(nameof(Db.Zone.MinStaff)).IsModified || entry.Property(nameof(Db.Zone.Status)).IsModified))
            { workforce = true; staffPool = true; config = true; }
            if (entry.Entity is Db.UserAccount && (entry.State != EntityState.Modified
                || entry.Property(nameof(Db.UserAccount.Status)).IsModified || entry.Property(nameof(Db.UserAccount.RoleId)).IsModified
                || entry.Property(nameof(Db.UserAccount.SpecialtyId)).IsModified)) workforce = true;
            if (entry.Entity is Db.NotificationRecipient recipient && recipient.DeliveryChannel == "IN_APP") users.Add(recipient.UserId);
        }
        staff.Remove(Guid.Empty);
        return new(tasks, users.ToArray(), events, incidents, health, workforce, staff.ToArray(), staffPool, recommendations, config);
    }

    // Delivery failure must never turn an already committed command into an HTTP failure.
    // No durable socket outbox in Phase 1: reconnect + periodic REST reconciliation recover missed invalidations.
    public static async Task PublishSafely(IRealtimePublisher? publisher, RealtimeChanges changes, ILogger? log = null)
    {
        if (publisher is null || !changes.TasksChanged && !changes.EventsChanged && !changes.IncidentsChanged
            && !changes.HealthChanged && !changes.WorkforceChanged && !changes.ConfigChanged && !changes.RecommendationsChanged
            && !changes.StaffPoolChanged && (changes.StaffUsers?.Length ?? 0) == 0 && changes.NotificationUsers.Length == 0) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await publisher.Publish(changes, timeout.Token); }
        catch (Exception error) { log?.LogWarning("Realtime invalidation failed after commit ({ErrorType}); clients will reconcile.", error.GetType().Name); }
    }
}
