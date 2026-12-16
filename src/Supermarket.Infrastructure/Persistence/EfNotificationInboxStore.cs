using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Supermarket.Infrastructure.Realtime;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Infrastructure.Persistence;

public sealed class EfNotificationInboxStore(AppDbContext db, IRealtimePublisher? realtime = null, ILogger<EfNotificationInboxStore>? log = null) : INotificationInboxStore
{
    public async Task<NotificationView[]> Latest(Guid userId, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 100);
        var rows = await db.NotificationRecipients.AsNoTracking()
            .Where(recipient => recipient.UserId == userId && recipient.DeliveryChannel == "IN_APP")
            .Join(db.Notifications.AsNoTracking(), recipient => recipient.NotificationId, notification => notification.NotificationId,
                (recipient, notification) => new { recipient, notification })
            .OrderByDescending(row => row.notification.CreatedAt)
            .ThenByDescending(row => row.notification.NotificationId)
            .Take(limit)
            .Select(row => new NotificationView(row.notification.NotificationId, row.notification.NotificationType,
                row.notification.Title, row.notification.Message, row.notification.Severity, row.notification.TaskId,
                row.notification.EventId, row.notification.CreatedAt, row.recipient.ReadAt, row.notification.IncidentId))
            .ToArrayAsync(ct);
        return rows.Select(Utc).ToArray();
    }

    // SQL datetime2 stores UTC clock values without DateTime.Kind. Tag them on read;
    // never shift the stored ticks or rely on the API server's local time zone.
    internal static NotificationView Utc(NotificationView row) => row with
    {
        CreatedAt = DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
        ReadAt = row.ReadAt is { } readAt ? DateTime.SpecifyKind(readAt, DateTimeKind.Utc) : null
    };

    public async Task<int> MarkAllRead(Guid userId, DateTime readAt, CancellationToken ct)
    {
        var count = await db.NotificationRecipients
            .Where(recipient => recipient.UserId == userId && recipient.DeliveryChannel == "IN_APP" && recipient.ReadAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(recipient => recipient.ReadAt, readAt), ct);
        if (count > 0) await RealtimeChangeCollector.PublishSafely(realtime, new(false, [userId]), log);
        return count;
    }

    public async Task<int> MarkRead(Guid userId, Guid notificationId, DateTime readAt, CancellationToken ct)
    {
        var count = await db.NotificationRecipients
            .Where(recipient => recipient.UserId == userId && recipient.NotificationId == notificationId
                && recipient.DeliveryChannel == "IN_APP" && recipient.ReadAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(recipient => recipient.ReadAt, readAt), ct);
        if (count > 0) await RealtimeChangeCollector.PublishSafely(realtime, new(false, [userId]), log);
        return count;
    }
}
