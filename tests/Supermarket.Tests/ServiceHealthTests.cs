using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Infrastructure.Monitoring;
using Supermarket.Infrastructure.Notifications;
using Supermarket.Infrastructure.Persistence.Scaffolded;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Supermarket.Tests;

/// <summary>ST-FE12-015 and IT-FE12-016: four-state service checks, event opening after repeated failures and qualified recovery.</summary>
public sealed class ServiceHealthTests
{
    private sealed class HealthUpdates : IHealthUpdates
    {
        public int Count;
        public void Changed() => Count++;
    }

    [Fact]
    public async Task LiveChecksSignalRefreshEvenWhenHistoryIsUnavailable()
    {
        var probe = new ScriptedProbe();
        var updates = new HealthUpdates();
        var health = new ServiceHealth(new ServiceHealthState(), probe, new FlakyHistory { Down = true },
            new ServiceHealthOptions(), new Clock(), updates);
        probe.Set("Database", "UNAVAILABLE");
        await health.Check("check-1", default);
        await health.Check("check-2", default);
        Assert.Equal(2, updates.Count);
        var snapshot = await health.Read(default);
        Assert.False(snapshot.HistoryAvailable);
        Assert.Equal("UNAVAILABLE", snapshot.Services.Single(x => x.Service == "Database").Status);
        Assert.Equal(2, updates.Count); // Reading never creates another invalidation.
    }

    private static readonly StoreCalendar Calendar = new(StoreCalendar.Zone(null));

    [Fact]
    public async Task ProbeReportsHealthyDegradedUnavailableAndUnknownFromTheObservedState()
    {
        await using var connection = await Open();
        var options = new ServiceHealthOptions { TimeoutSeconds = 2, SlowMilliseconds = 200 };

        var healthy = await Probe(connection, options, Ai(HttpStatusCode.OK, """{"status":"ready"}""")).Observe("AI", "ref-1", default);
        var slow = await Probe(connection, options, Ai(HttpStatusCode.OK, """{"status":"ready"}""", delayMs: 400)).Observe("AI", "ref-2", default);
        var down = await Probe(connection, options, Ai(HttpStatusCode.ServiceUnavailable, "{}")).Observe("AI", "ref-3", default);
        var cache = await Probe(connection, options, Ai(HttpStatusCode.OK, "{}")).Observe("Cache", "ref-4", default);
        var push = await Probe(connection, options, Ai(HttpStatusCode.OK, "{}")).Observe("Notifications", "ref-5", default);
        var database = await Probe(connection, options, Ai(HttpStatusCode.OK, "{}")).Observe("Database", "ref-6", default);
        var backend = await Probe(connection, options, Ai(HttpStatusCode.OK, "{}")).Observe("Backend", "ref-7", default);

        Assert.Equal(("HEALTHY", "INFO"), (healthy.Status, healthy.Severity));
        Assert.Equal(("DEGRADED", "WARNING", "The response exceeded the slow-check threshold."), (slow.Status, slow.Severity, slow.Summary));
        Assert.Equal(("UNAVAILABLE", "ERROR", "AI health returned HTTP 503."), (down.Status, down.Severity, down.Summary));
        Assert.Equal("UNKNOWN", cache.Status);
        Assert.Equal("UNKNOWN", push.Status);
        Assert.Equal("HEALTHY", database.Status);
        Assert.Equal("HEALTHY", backend.Status);
        foreach (var check in new[] { healthy, slow, down, cache, push, database, backend })
        {
            Assert.NotNull(check.CheckedAt);
            Assert.Equal(TimeSpan.FromHours(7), check.CheckedAt!.Value.Offset);
            Assert.NotNull(check.ResponseMs);
            Assert.StartsWith("ref-", check.Reference);
        }
    }

    [Fact]
    public async Task TimeoutAndBrokenDatabaseAreUnavailableWithASafeSummary()
    {
        await using var connection = await Open();
        var options = new ServiceHealthOptions { TimeoutSeconds = 1, SlowMilliseconds = 500 };
        var timeout = await Probe(connection, options, Ai(HttpStatusCode.OK, "{}", delayMs: 3000)).Observe("AI", "r", default);
        await using var missing = new SqliteConnection("Data Source=/nonexistent-folder/health.db;Mode=ReadOnly");
        var database = await Probe(missing, new ServiceHealthOptions { TimeoutSeconds = 5, SlowMilliseconds = 4000 },
            Ai(HttpStatusCode.OK, "{}")).Observe("Database", "r", default);

        Assert.Equal(("UNAVAILABLE", "The health check timed out."), (timeout.Status, timeout.Summary));
        Assert.Equal(("UNAVAILABLE", "The dependency check failed."), (database.Status, database.Summary));
        Assert.DoesNotContain("Data Source", database.Summary);
    }

    [Fact]
    public async Task RepeatedFailuresOpenOneEventAndOnlyQualifiedRecoveryResolvesIt()
    {
        await using var connection = await Open();
        var probe = new ScriptedProbe();
        var (health, db) = Health(connection, probe);

        probe.Set("AI", "UNAVAILABLE"); probe.Set("Cache", "UNAVAILABLE");
        await health.Check("c1", default);
        Assert.Empty(await Events(db));                     // one failure is not enough

        await health.Check("c2", default);
        var opened = await Events(db);
        Assert.Equal(2, opened.Count);
        Assert.All(opened, e => Assert.Null(e.ResolvedAt));

        await health.Check("c3", default);                  // still failing: same events, no duplicates
        Assert.Equal(2, (await Events(db)).Count);

        probe.Set("AI", "HEALTHY");
        await health.Check("c4", default);
        Assert.Null((await Events(db)).Single(e => e.ServiceName == "AI").ResolvedAt);   // one success is not a recovery

        await health.Check("c5", default);
        var after = await Events(db);
        var ai = after.Single(e => e.ServiceName == "AI");
        var cache = after.Single(e => e.ServiceName == "Cache");
        Assert.NotNull(ai.ResolvedAt);
        Assert.True(ai.ResolvedAt >= ai.DetectedAt);
        Assert.Null(cache.ResolvedAt);                      // unrelated issue stays open
        Assert.Equal(2, after.Count);

        var view = await health.Read(default);
        Assert.True(view.HistoryAvailable);
        Assert.Contains(view.Issues, i => i.Service == "AI" && i.ResolvedAt != null);
        Assert.Contains(view.Issues, i => i.Service == "Cache" && i.ResolvedAt == null);
        Assert.Equal("HEALTHY", view.Services.Single(s => s.Service == "AI").Status);
    }

    [Fact]
    public async Task UnknownBreaksAFailureRunAndDegradedUpdatesTheOpenEvent()
    {
        await using var connection = await Open();
        var probe = new ScriptedProbe();
        var (health, db) = Health(connection, probe);

        probe.Set("AI", "UNAVAILABLE"); await health.Check("a", default);
        probe.Set("AI", "UNKNOWN"); await health.Check("b", default);
        probe.Set("AI", "UNAVAILABLE"); await health.Check("c", default);
        Assert.Empty(await Events(db));

        probe.Set("AI", "DEGRADED"); await health.Check("d", default);
        var open = Assert.Single(await Events(db));
        Assert.Equal("DEGRADED", open.Status);
        Assert.Null(open.ResolvedAt);
    }

    [Fact]
    public async Task ChecksAreReplayedWhenTheHistoryStoreComesBack()
    {
        var probe = new ScriptedProbe();
        var history = new FlakyHistory { Down = true };
        var health = new ServiceHealth(new ServiceHealthState(), probe, history, new ServiceHealthOptions(), new Clock());

        probe.Set("Database", "UNAVAILABLE");
        await health.Check("1", default);
        await health.Check("2", default);
        Assert.Empty(history.Saved);
        Assert.False((await health.Read(default)).HistoryAvailable);

        history.Down = false;
        probe.Set("Database", "HEALTHY");
        await health.Check("3", default);
        Assert.Contains(history.Saved, c => c.Service == "Database" && c.Status == "UNAVAILABLE" && c.Reference == "2");
    }

    [Fact]
    public async Task AStaleLastCheckIsReportedAsUnknown()
    {
        var probe = new ScriptedProbe();
        var clock = new Clock();
        var health = new ServiceHealth(new ServiceHealthState(), probe, new FlakyHistory(), new ServiceHealthOptions { IntervalSeconds = 30, TimeoutSeconds = 5 }, clock);
        await health.Check("x", default);
        Assert.All((await health.Read(default)).Services, s => Assert.Equal("HEALTHY", s.Status));
        clock.UtcNow = clock.UtcNow.AddMinutes(2);
        Assert.All((await health.Read(default)).Services, s => Assert.Equal(("UNKNOWN", "Last check is stale."), (s.Status, s.Summary)));
    }

    private static (ServiceHealth, AppDbContext) Health(SqliteConnection connection, IServiceProbe probe)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var options = new ServiceHealthOptions();
        var clock = new Clock();
        var history = new EfServiceHealthHistory(db, Calendar, clock, options, NullLogger<EfServiceHealthHistory>.Instance);
        return (new ServiceHealth(new ServiceHealthState(), probe, history, options, clock), db);
    }

    private static async Task<List<ServiceHealthEvent>> Events(AppDbContext db) =>
        await db.ServiceHealthEvents.AsNoTracking().ToListAsync();

    private static SystemServiceProbe Probe(SqliteConnection connection, ServiceHealthOptions options, HttpMessageHandler ai)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        return new SystemServiceProbe(new Clients(ai), db, new Lifetime(), FirebasePushSender.Create(new FirebaseOptions(), NullLogger<FirebasePushSender>.Instance),
            Options.Create(new FirebaseOptions()), Options.Create(new PushDeliveryOptions()), options, new Clock(), Calendar,
            NullLogger<SystemServiceProbe>.Instance);
    }

    private static Handler Ai(HttpStatusCode status, string body, int delayMs = 0) => new(status, body, delayMs);

    private static async Task<SqliteConnection> Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE ServiceHealthEvent (health_event_id TEXT PRIMARY KEY, service_name TEXT NOT NULL CHECK (length(trim(service_name)) > 0),
                status TEXT NOT NULL CHECK (length(trim(status)) > 0), error_summary TEXT, detected_at TEXT NOT NULL, resolved_at TEXT,
                CHECK (resolved_at IS NULL OR resolved_at >= detected_at));
            """;
        await command.ExecuteNonQueryAsync();
        return connection;
    }

    private sealed class ScriptedProbe : IServiceProbe
    {
        private readonly Dictionary<string, string> states = new();
        private int tick;
        public void Set(string service, string status) => states[service] = status;
        public Task<ServiceCheck> Observe(string service, string reference, CancellationToken ct)
        {
            var at = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.FromHours(7)).AddSeconds(Interlocked.Increment(ref tick));
            var status = states.GetValueOrDefault(service, "HEALTHY");
            return Task.FromResult(new ServiceCheck(service, status, at, 12, status == "HEALTHY" ? "INFO" : "ERROR",
                status == "HEALTHY" ? "ok" : "The dependency check failed.", reference));
        }
    }

    private sealed class FlakyHistory : IServiceHealthHistory
    {
        public bool Down { get; set; }
        public List<ServiceCheck> Saved { get; } = new();
        public Task Save(IReadOnlyList<ServiceCheck> qualified, CancellationToken ct)
        {
            if (Down) throw new HealthHistoryUnavailableException();
            Saved.AddRange(qualified);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ServiceIssue>> Recent(CancellationToken ct) =>
            Down ? throw new HealthHistoryUnavailableException() : Task.FromResult<IReadOnlyList<ServiceIssue>>([]);
    }

    private sealed class Clock : IClock { public DateTime UtcNow { get; set; } = new(2026, 12, 11, 3, 0, 30, DateTimeKind.Utc); }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public Lifetime() { var started = new CancellationTokenSource(); started.Cancel(); ApplicationStarted = started.Token; }
        public CancellationToken ApplicationStarted { get; }
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://ai.test/") };
    }

    private sealed class Handler(HttpStatusCode status, string body, int delayMs) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
