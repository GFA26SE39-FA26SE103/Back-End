using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Persistence;
using Xunit;
using Db = Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Tests;

/// <summary>Notification writes and dedup reads use the real EF store. Task/Incident/roster inputs are isolated fixtures.</summary>
public sealed class SlaNotificationPersistenceTests
{
    private static readonly DateTime Started = new(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc);
    private sealed class Clock : IClock { public DateTime UtcNow => Started.AddMinutes(20); }
    private sealed class ReadySchema : ITaskSchema { public Task<bool> Ready(CancellationToken ct) => Task.FromResult(true); }
    private static Db.AppDbContext Context(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlite(connection).Options);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WarningAndBreachPersistWithRecipientsAndFreshTickDoesNotDuplicate(bool incident)
    {
        await using var connection = await Open();
        var (inputs, op, manager) = Inputs(incident);
        var expected = incident ? 2 : 4;
        await using (var db = Context(connection))
            Assert.Equal(expected, await Monitor(db, inputs).Tick(default));

        await using (var read = Context(connection))
        {
            var notifications = await read.Notifications.AsNoTracking().ToListAsync();
            var recipients = await read.NotificationRecipients.AsNoTracking().ToListAsync();
            Assert.Equal(expected, notifications.Count);
            Assert.Equal(expected / 2 * 3, recipients.Count);
            foreach (var n in notifications)
            {
                Assert.Equal(incident, n.TaskId is null);
                var actual = recipients.Where(r => r.NotificationId == n.NotificationId).Select(r => r.UserId).Order().ToArray();
                Assert.Equal((n.NotificationType.EndsWith("WARNING") ? new[] { op } : new[] { op, manager }).Order().ToArray(), actual);
            }
        }
        await using (var next = Context(connection))
            Assert.Equal(0, await Monitor(next, inputs).Tick(default));
        await using var final = Context(connection);
        Assert.Equal(expected, await final.Notifications.CountAsync());
        Assert.Equal(expected / 2 * 3, await final.NotificationRecipients.CountAsync());
    }

    [Fact]
    public async Task RecipientFailureRollsBackNotificationsAndNextTickCanRetry()
    {
        await using var connection = await Open();
        var (inputs, _, _) = Inputs(false);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TRIGGER fail_recipient BEFORE INSERT ON NotificationRecipient BEGIN SELECT RAISE(ABORT, 'fixture recipient failure'); END;";
            await command.ExecuteNonQueryAsync();
        }
        await using (var write = Context(connection))
            await Assert.ThrowsAsync<DbUpdateException>(() => Monitor(write, inputs).Tick(default));
        await using (var read = Context(connection))
        {
            Assert.Equal(0, await read.Notifications.CountAsync());
            Assert.Equal(0, await read.NotificationRecipients.CountAsync());
        }
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TRIGGER fail_recipient";
            await command.ExecuteNonQueryAsync();
        }
        await using (var retry = Context(connection))
            Assert.Equal(4, await Monitor(retry, inputs).Tick(default));
        await using var final = Context(connection);
        Assert.Equal(4, await final.Notifications.CountAsync());
        Assert.Equal(6, await final.NotificationRecipients.CountAsync());
    }

    private static SlaMonitor Monitor(Db.AppDbContext db, MonitoringSetupTests.MemoryStore inputs)
    {
        var clock = new Clock();
        var store = new NotificationStore(new EfSetupStore(db, clock), inputs);
        return new SlaMonitor(store, clock, new TaskNotifier(store, clock), new ReadySchema());
    }

    private static (MonitoringSetupTests.MemoryStore Store, Guid Operator, Guid Manager) Inputs(bool incident)
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var users = new List<Guid>();
        foreach (var name in new[] { "OPERATOR", "MANAGER" })
        {
            var role = new Role { RoleId = Guid.NewGuid(), Name = name };
            var user = new UserAccount { UserId = Guid.NewGuid(), RoleId = role.RoleId, Status = "ACTIVE", FullName = name };
            store.Values.Add(role); store.Values.Add(user); users.Add(user.UserId);
        }
        if (incident)
            store.Values.Add(new Incident { IncidentId = Guid.NewGuid(), Title = "Incident fixture", Status = "DETECTED",
                CreatedAt = Started, ResolutionDeadlineAt = Started.AddMinutes(10) });
        else
            store.Values.Add(new WorkTask { TaskId = Guid.NewGuid(), Title = "Task fixture", Status = WorkTaskStatus.Offered,
                Priority = "HIGH", CreatedAt = Started, ResponseDeadlineAt = Started.AddMinutes(5), ResolutionDeadlineAt = Started.AddMinutes(10) });
        return (store, users[0], users[1]);
    }

    // Only read-only source inputs are mocked; all notification persistence and transaction semantics are production EF.
    private sealed class NotificationStore(ISetupStore ef, ISetupStore inputs) : ISetupStore
    {
        private ISetupStore For<T>() => typeof(T) == typeof(Notification) || typeof(T) == typeof(NotificationRecipient) ? ef : inputs;
        public Task<T?> Find<T>(Guid id, CancellationToken ct = default) where T : Entity, new() => For<T>().Find<T>(id, ct);
        public Task<List<T>> List<T>(Expression<Func<T, bool>>? filter = null, CancellationToken ct = default) where T : Entity, new() => For<T>().List(filter, ct);
        public Task Add<T>(T entity, CancellationToken ct = default) where T : Entity, new() => ef.Add(entity, ct);
        public Task Update<T>(T entity, CancellationToken ct = default) where T : Entity, new() => ef.Update(entity, ct);
        public Task Remove<T>(T entity, CancellationToken ct = default) where T : Entity, new() => ef.Remove(entity, ct);
        public Task<T> Transaction<T>(Func<Task<T>> work, CancellationToken ct = default) => ef.Transaction(work, ct);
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
                delivered_at TEXT, read_at TEXT, attempt_count INTEGER NOT NULL DEFAULT 0, last_attempt_at TEXT, provider_status TEXT,
                FOREIGN KEY(notification_id) REFERENCES Notification(notification_id));
            """;
        await command.ExecuteNonQueryAsync();
        return connection;
    }
}
