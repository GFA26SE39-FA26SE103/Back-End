using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Persistence;
using Supermarket.Infrastructure.Realtime;
using Xunit;
using Db = Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Tests;

public sealed class RealtimeUpdatesTests
{
    [Fact]
    public void ReassignmentInvalidatesBothStaffWithoutBroadcastingTheTask()
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        var previous = Guid.NewGuid(); var next = Guid.NewGuid();
        var task = new Db.Task { TaskId = Guid.NewGuid(), CurrentAssigneeUserId = previous };
        db.Attach(task); task.CurrentAssigneeUserId = next;
        var changes = RealtimeChangeCollector.Capture(db);
        Assert.Contains(previous, changes.StaffUsers ?? []);
        Assert.Contains(next, changes.StaffUsers ?? []);
        Assert.Empty(changes.NotificationUsers);
    }

    [Fact]
    public void OffersAndShiftChangesTargetTheirStaffUsers()
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        var offered = Guid.NewGuid(); var scheduled = Guid.NewGuid();
        db.TaskOffers.Add(new Db.TaskOffer { OfferId = Guid.NewGuid(), StaffUserId = offered });
        db.ShiftAssignments.Add(new Db.ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = scheduled });
        var changes = RealtimeChangeCollector.Capture(db);
        Assert.Contains(offered, changes.StaffUsers ?? []);
        Assert.Contains(scheduled, changes.StaffUsers ?? []);
        Assert.False(changes.StaffPoolChanged);
    }

    [Fact]
    public void CatalogAndRecommendationWritesHaveSeparateInvalidations()
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.TaskTypes.Add(new Db.TaskType { TaskTypeId = Guid.NewGuid() });
        Assert.True(RealtimeChangeCollector.Capture(db).ConfigChanged);
        db.ChangeTracker.Clear();
        db.Recommendations.Add(new Db.Recommendation { RecommendationId = Guid.NewGuid() });
        Assert.True(RealtimeChangeCollector.Capture(db).RecommendationsChanged);
        Assert.False(RealtimeChangeCollector.Capture(db).ConfigChanged);
    }

    [Fact]
    public void CacheRevisionAdvancesOnInvalidation()
    {
        var revision = new ReadModelRevision(); var before = revision.Current;
        revision.Changed(); Assert.NotEqual(before, revision.Current);
        Assert.NotEqual(revision.CacheKey, new ReadModelRevision().CacheKey);
    }
    [Theory]
    [InlineData(typeof(Db.Shift))]
    [InlineData(typeof(Db.ShiftAssignment))]
    [InlineData(typeof(Db.StaffZoneAssignment))]
    [InlineData(typeof(Db.StaffUnavailability))]
    [InlineData(typeof(Db.ShiftSwapRequest))]
    [InlineData(typeof(Db.Zone))]
    [InlineData(typeof(Db.UserAccount))]
    public void WorkforceWritesInvalidateScheduleWithoutCreatingNotifications(Type entityType)
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Add(Activator.CreateInstance(entityType)!);
        var changes = RealtimeChangeCollector.Capture(db);
        Assert.True(changes.WorkforceChanged);
        Assert.Empty(changes.NotificationUsers);
    }

    [Theory]
    [InlineData(typeof(Db.Camera))]
    [InlineData(typeof(Db.CameraConnection))]
    [InlineData(typeof(Db.CameraHealthEvent))]
    public void CameraHealthWritesInvalidateHealthSnapshot(Type entityType)
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Add(Activator.CreateInstance(entityType)!);
        var changes = RealtimeChangeCollector.Capture(db);
        Assert.True(changes.HealthChanged);
        Assert.False(changes.TasksChanged);
    }

    [Fact]
    public void EventLifecycleAndIncidentChangesAreDetectedWithoutFrameMetricBroadcasts()
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        var ev = new Db.OperationalEvent { EventId = Guid.NewGuid(), Status = "ACTIVE", Priority = "WARNING", MetadataJson = "{}" };
        db.Attach(ev);
        ev.MetricValue = 8;
        Assert.False(RealtimeChangeCollector.Capture(db).EventsChanged);
        ev.Priority = "CRITICAL";
        Assert.True(RealtimeChangeCollector.Capture(db).EventsChanged);
        db.ChangeTracker.Clear();
        db.Incidents.Add(new Db.Incident { IncidentId = Guid.NewGuid() });
        Assert.True(RealtimeChangeCollector.Capture(db).IncidentsChanged);
    }

    [Fact]
    public void RuntimeBufferIsBoundedAndCoalescesRepeatedCameraUpdates()
    {
        var buffer = new CameraInvalidationBuffer(2);
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var third = Guid.NewGuid();
        for (var i = 0; i < 100; i++) buffer.Changed(first);
        Assert.Equal([first], buffer.Drain());
        buffer.Changed(first); buffer.Changed(second); buffer.Changed(third);
        Assert.Equal([second, third], buffer.Drain());
        Assert.Empty(buffer.Drain());
    }

    [Fact]
    public void HealthInvalidationUsesOneDirtyBitRegardlessOfProbeBurstSize()
    {
        var signal = new HealthInvalidationSignal();
        Assert.False(signal.Take());
        for (var i = 0; i < 10000; i++) signal.Changed();
        Assert.True(signal.Take());
        Assert.False(signal.Take());
        signal.Changed();
        Assert.True(signal.Take());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task HealthAndWorkforceOnlyChangesAreNotDroppedBySafePublisher(bool health, bool workforce)
    {
        var publisher = new Publisher();
        await RealtimeChangeCollector.PublishSafely(publisher, new(false, [], HealthChanged: health, WorkforceChanged: workforce));
        var changes = Assert.Single(publisher.Published);
        Assert.Equal(health, changes.HealthChanged);
        Assert.Equal(workforce, changes.WorkforceChanged);
    }

    private sealed class Clock : IClock { public DateTime UtcNow => DateTime.UtcNow; }
    private sealed class Publisher : IRealtimePublisher
    {
        public List<RealtimeChanges> Published { get; } = [];
        public Func<System.Threading.Tasks.Task>? Check;
        public async System.Threading.Tasks.Task Publish(RealtimeChanges changes, CancellationToken ct)
        {
            Published.Add(changes);
            if (Check is not null) await Check();
        }
    }

    private static async Task<SqliteConnection> Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Notification (notification_id TEXT PRIMARY KEY, task_id TEXT, incident_id TEXT, camera_id TEXT,
                notification_type TEXT NOT NULL, title TEXT NOT NULL, message TEXT NOT NULL, severity TEXT, created_at TEXT NOT NULL, event_id TEXT);
            CREATE TABLE NotificationRecipient (notification_recipient_id TEXT PRIMARY KEY, notification_id TEXT NOT NULL,
                user_id TEXT NOT NULL, delivery_channel TEXT NOT NULL, delivery_status TEXT NOT NULL, recipient_reason TEXT,
                delivered_at TEXT, read_at TEXT, attempt_count INTEGER NOT NULL DEFAULT 0, last_attempt_at TEXT, provider_status TEXT);
            """;
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    private static Db.AppDbContext Context(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite(connection).Options);

    private static async Task<Guid> AddNotice(EfSetupStore store, Guid user)
    {
        var id = Guid.NewGuid();
        await store.Add(new Notification { NotificationId = id, NotificationType = "TASK_CREATED", Title = "New task", Message = "Task", CreatedAt = DateTime.UtcNow });
        await store.Add(new NotificationRecipient { NotificationRecipientId = Guid.NewGuid(), NotificationId = id, UserId = user,
            DeliveryChannel = "IN_APP", DeliveryStatus = "SENT" });
        return id;
    }

    [Fact]
    public async Task CommitPublishesOnlyAfterRowsAreSavedAndSocketFailureDoesNotUndoCommit()
    {
        await using var connection = await Open();
        await using var db = Context(connection);
        var user = Guid.NewGuid();
        var publisher = new Publisher { Check = async () =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM NotificationRecipient";
            Assert.Equal(1L, await command.ExecuteScalarAsync());
            throw new InvalidOperationException("Socket disconnected");
        } };
        var store = new EfSetupStore(db, new Clock(), publisher);
        var id = await store.Transaction(() => AddNotice(store, user));
        Assert.Equal(user, Assert.Single(Assert.Single(publisher.Published).NotificationUsers));
        Assert.Equal(id, (await db.Notifications.SingleAsync()).NotificationId);
    }

    [Fact]
    public async Task RollbackDoesNotPublishOrPersist()
    {
        await using var connection = await Open();
        await using var db = Context(connection);
        var publisher = new Publisher();
        var store = new EfSetupStore(db, new Clock(), publisher);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Transaction<int>(async () =>
        {
            await AddNotice(store, Guid.NewGuid());
            throw new InvalidOperationException("Rejected");
        }));
        Assert.Empty(publisher.Published);
        Assert.Empty(await db.Notifications.ToListAsync());
    }

    [Fact]
    public async Task ReadStateTargetsOnlyTheCallerAndDoesNotRepublishNoOpReads()
    {
        await using var connection = await Open();
        await using var db = Context(connection);
        var owner = Guid.NewGuid();
        var store = new EfSetupStore(db, new Clock());
        var id = await store.Transaction(() => AddNotice(store, owner));
        var publisher = new Publisher();
        var inbox = new EfNotificationInboxStore(db, publisher);
        Assert.Equal(0, await inbox.MarkRead(Guid.NewGuid(), id, DateTime.UtcNow, default));
        Assert.Empty(publisher.Published);
        Assert.Equal(1, await inbox.MarkRead(owner, id, DateTime.UtcNow, default));
        Assert.Equal(owner, Assert.Single(Assert.Single(publisher.Published).NotificationUsers));
        Assert.Equal(0, await inbox.MarkRead(owner, id, DateTime.UtcNow, default));
        Assert.Single(publisher.Published);
    }

    [Fact]
    public void LateDetectionEvidenceInvalidatesTasksButPerFrameMetricsDoNot()
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        var ev = new Db.OperationalEvent { EventId = Guid.NewGuid(), MetadataJson = "{}" };
        db.Attach(ev);
        ev.MetricValue = 4;
        ev.MetadataJson = "{\"peopleCount\":4}";
        Assert.False(RealtimeChangeCollector.Capture(db).TasksChanged);
        ev.MetadataJson = System.Text.Json.JsonSerializer.Serialize(new { evidenceFrames = new[] {
            new EventEvidenceRecord("CRITICAL", Guid.NewGuid(), Guid.NewGuid(), 1, DateTime.UtcNow, "evidence-token") } });
        Assert.True(RealtimeChangeCollector.Capture(db).TasksChanged);
    }

    [Fact]
    public void TaskOfferAndEvidenceMutationsInvalidateTasksWithoutInventingNotifications()
    {
        using var db = new Db.AppDbContext(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.TaskOffers.Add(new Db.TaskOffer { OfferId = Guid.NewGuid(), TaskId = Guid.NewGuid() });
        db.TaskEvidences.Add(new Db.TaskEvidence { EvidenceId = Guid.NewGuid(), TaskId = Guid.NewGuid() });
        var changes = RealtimeChangeCollector.Capture(db);
        Assert.True(changes.TasksChanged);
        Assert.Empty(changes.NotificationUsers);
    }
}
