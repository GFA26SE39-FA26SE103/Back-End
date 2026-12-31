using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ClosedXML.Excel;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure;
using Supermarket.Infrastructure.Caching;
using Supermarket.Infrastructure.Persistence;
using Supermarket.Infrastructure.Persistence.Scaffolded;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;
using Task = System.Threading.Tasks.Task;
using Zone = Supermarket.Domain.Zone;

namespace Supermarket.Tests;

public sealed class ManagerAnalyticsTests
{
    private static readonly DateTime Now = new(2026, 11, 6, 5, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ZoneId = Guid.NewGuid();
    private sealed class Clock : IClock { public DateTime UtcNow => Now; }
    private sealed class ManualClock : IClock { public DateTime UtcNow { get; set; } = Now; }
    private sealed class Queries(params AnalyticsBucket[] rows) : IAnalyticsQueries
    {
        public async IAsyncEnumerable<ActivityInstant> Activity(AnalyticsWindow window, bool details = false)
        {
            await Task.CompletedTask;
            var time = new DateTime(2026, 11, 1, 17, 5, 0, DateTimeKind.Utc);
            if (time.AddDays(-7) >= window.FromUtc) yield return new(ZoneId, time.AddDays(-7), true);
            yield return new(ZoneId, time, true);
            yield return new(ZoneId, time.AddMinutes(10), false);
        }
        public AnalyticsWindow? Window { get; private set; }
        public int Reads { get; private set; }
        public bool Fail { get; set; }
        public Task<List<AnalyticsBucket>> Read(AnalyticsWindow window, CancellationToken ct)
        {
            Reads++;
            Window = window;
            if (Fail) throw new AppError("ANALYTICS_UNAVAILABLE", "Analytics data is temporarily unavailable. Retry later.", 503);
            return Task.FromResult(rows.ToList());
        }
        public Dictionary<string, TrafficTotals[]> Measured { get; } = [];
        public Task<List<TrafficTotals>> Traffic(AnalyticsWindow window, string source, CancellationToken ct)
            => Task.FromResult(Measured.GetValueOrDefault(source, []).ToList());
        public Dictionary<string, WaitTotals[]> Finished { get; } = [];
        public Task<List<WaitTotals>> Waits(AnalyticsWindow window, string source, CancellationToken ct)
            => Task.FromResult(Finished.GetValueOrDefault(source, []).ToList());
        public List<StaffTaskTotals> People { get; } = [];
        public Task<List<StaffTaskTotals>> Staff(AnalyticsWindow window, CancellationToken ct) => Task.FromResult(People);
    }
    private static MonitoringSetupTests.MemoryStore Store() => new() { Values = { new Zone { ZoneId = ZoneId, Name = "Checkout" } } };
    private static ManagerAnalytics Service(Queries queries, string role = "MANAGER", StoreCalendar? calendar = null, MonitoringSetupTests.MemoryStore? store = null)
        => new(queries, store ?? Store(), new MonitoringSetupTests.User(role), new Clock(), calendar ?? new(StoreCalendar.Zone(null)));
    private static AnalyticsBucket Bucket(string domain, string status, int count = 1, int day = 0, string? priority = null,
        int responseSamples = 0, double responseSeconds = 0, int resolutionSamples = 0, double resolutionSeconds = 0,
        string responseSla = "EXCLUDED", string resolutionSla = "EXCLUDED")
        => new(domain, day, ZoneId, status, priority, count, responseSamples, responseSeconds, resolutionSamples, resolutionSeconds, responseSla, resolutionSla);

    [Fact]
    public async Task HeatmapSelectionUsesStoreHourWeekdayAndSource()
    {
        var service = Service(new Queries());
        var cell = new HeatmapSelection(ZoneId, null, null, 0, 0, "INCIDENTS");
        var result = await service.Records(cell, default);
        Assert.False(Assert.Single(result.Records).IsEvent);
        Assert.Equal(1, Assert.Single(result.Counts).Value);
        Assert.Empty((await service.Records(cell with { Hour = 17 }, default)).Records);
        Assert.Empty((await service.Records(cell with { Weekday = 6 }, default)).Records);
        await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() => service.Records(cell with { Hour = 24 }, default));
    }

    [Theory]
    [InlineData("Day", 6)]
    [InlineData("Week", 2)]
    [InlineData("Month", 1)]
    public async Task HeatmapUsesStoreCalendar(string preset, int first)
    {
        var service = Service(new Queries());
        var result = await service.Heatmap(new(), default, preset);
        Assert.Equal(new DateOnly(2026, 11, first), result.Period.From);
        Assert.Equal(new DateOnly(2026, 11, 6), result.Period.To);
        await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            service.Heatmap(new(result.Period.From), default, preset));
    }

    [Fact]
    public async Task DistinctMondaysStaySeparate()
    {
        var result = await Service(new Queries()).Heatmap(new(new DateOnly(2026, 10, 26)), default);
        Assert.Equal(2, result.Cells.Length);
        Assert.All(result.Cells, c => Assert.Equal(0, c.Weekday));
        Assert.Equal(2, result.Cells.Select(c => c.Date).Distinct().Count());
    }

    [Fact]
    public async Task HeatmapGroupsByStoreWeekdayAndSeparatesSources()
    {
        var result = await Service(new Queries()).Heatmap(new(), default);
        Assert.Equal(new ActivityCell(ZoneId, 0, 0, 1, 1, new(2026, 11, 2)), Assert.Single(result.Cells));
        Assert.Equal(ZoneId, Assert.Single(result.Zones).ZoneId);
    }

    [Fact]
    public async Task DashboardSectionsShareOneSnapshotPerFilterWhileExportsReadFreshData()
    {
        var queries = new Queries(Bucket("EVENT", "ACTIVE"));
        var cache = new RedisReadCache(NullLogger<RedisReadCache>.Instance, new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var clock = new ManualClock();
        var analytics = new ManagerAnalytics(queries, Store(), new MonitoringSetupTests.User("MANAGER"), clock,
            new(StoreCalendar.Zone(null)), cache);

        var overview = await analytics.Overview(new(), default);
        clock.UtcNow = Now.AddSeconds(10);
        var trends = await analytics.Trends(new(), default);
        var zones = await analytics.Zones(new(), default);

        Assert.Equal(1, queries.Reads);
        Assert.Equal(overview.Period.GeneratedAt, trends.Period.GeneratedAt);
        Assert.Equal(overview.Period.GeneratedAt, zones.Period.GeneratedAt);
        Assert.Equal(overview.Summary.Events.Total, Assert.Single(zones.Zones).Summary.Events.Total);

        Assert.Equal(clock.UtcNow, (await analytics.Overview(new(ZoneId: ZoneId), default)).Period.GeneratedAt);
        Assert.Equal(clock.UtcNow, (await analytics.Report(new(), default)).Period.GeneratedAt);
        Assert.Equal(3, queries.Reads);
    }

    [Fact]
    public async Task CommittedReadModelRevisionBypassesOldAnalyticsCacheEntries()
    {
        var queries = new Queries(Bucket("EVENT", "ACTIVE"));
        var cache = new RedisReadCache(NullLogger<RedisReadCache>.Instance, new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        var revision = new ReadModelRevision();
        var analytics = new ManagerAnalytics(queries, Store(), new MonitoringSetupTests.User("MANAGER"), new Clock(),
            new(StoreCalendar.Zone(null)), cache, revision);
        await analytics.Overview(new(), default); await analytics.Trends(new(), default);
        Assert.Equal(1, queries.Reads);
        revision.Changed();
        await analytics.Overview(new(), default);
        Assert.Equal(2, queries.Reads);
    }

    [Fact]
    public async Task DefaultWindowUsesSevenLocalDaysAndUtcBoundaries()
    {
        var queries = new Queries();
        var result = await Service(queries).Overview(new(), default);
        Assert.Equal(new DateOnly(2026, 10, 31), result.Period.From);
        Assert.Equal(new DateOnly(2026, 11, 6), result.Period.To);
        Assert.Equal(new DateTime(2026, 10, 30, 17, 0, 0, DateTimeKind.Utc), queries.Window!.FromUtc);
        Assert.Equal(new DateTime(2026, 11, 6, 17, 0, 0, DateTimeKind.Utc), queries.Window.ToUtcExclusive);
        Assert.Equal(Now, result.Period.GeneratedAt);
    }

    [Theory]
    [InlineData("2026-11-07", "2026-11-07")]
    [InlineData("2026-11-06", "2026-11-05")]
    [InlineData("2026-07-01", "2026-11-06")]
    [InlineData("0001-01-01", "0001-01-01")]
    public async Task InvalidRangesFailBeforeQuerying(string from, string to)
    {
        var queries = new Queries();
        var error = await Assert.ThrowsAsync<AppError>(() => Service(queries).Overview(new(DateOnly.Parse(from), DateOnly.Parse(to)), default));
        Assert.Equal(400, error.Status);
        Assert.Null(queries.Window);
    }

    [Fact]
    public async Task MissingZoneIs404AndEmptyZoneIs400()
    {
        var service = Service(new());
        Assert.Equal(404, (await Assert.ThrowsAsync<AppError>(() => service.Overview(new(ZoneId: Guid.NewGuid()), default))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<AppError>(() => service.Overview(new(ZoneId: Guid.Empty), default))).Status);
    }

    [Fact]
    public async Task EmptyPeriodReturnsZerosButDoesNotInventDurationsOrSlaRates()
    {
        var result = await Service(new()).Overview(new(), default);
        Assert.Equal(0, result.Summary.Events.Total);
        Assert.Equal(0, result.Summary.Tasks.Total);
        Assert.Null(result.Summary.Tasks.ResponseTime.AverageSeconds);
        Assert.Null(result.Summary.Tasks.ResolutionSla.MetPercent);
        Assert.Equal(0, result.Summary.Tasks.ByStatus["VERIFIED"]);
    }

    [Fact]
    public async Task AggregatesWeightedDurationsAndExplicitSlaDenominators()
    {
        var queries = new Queries(
            Bucket("EVENT", "ACTIVE", 2, priority: "CRITICAL"), Bucket("EVENT", "CLEARED", resolutionSamples: 1, resolutionSeconds: 300),
            Bucket("INCIDENT", "DISMISSED", 4), Bucket("INCIDENT", "CLOSED", resolutionSamples: 1, resolutionSeconds: 600),
            Bucket("TASK", "VERIFIED", 3, responseSamples: 3, responseSeconds: 90, resolutionSamples: 3, resolutionSeconds: 900, responseSla: "MET", resolutionSla: "MET"),
            Bucket("TASK", "IN_PROGRESS", responseSamples: 1, responseSeconds: 90, responseSla: "BREACHED", resolutionSla: "PENDING"),
            Bucket("TASK", "OFFERED", 2, responseSla: "UNAVAILABLE", resolutionSla: "UNAVAILABLE"), Bucket("TASK", "CANCELLED"));
        var result = (await Service(queries).Overview(new(), default)).Summary;
        Assert.Equal(3, result.Events.Total);
        Assert.Equal(2, result.Events.LatestCritical);
        Assert.Equal(4, result.Incidents.Dismissed);
        Assert.Equal(5, result.Incidents.Recorded);
        Assert.Equal(1, result.Incidents.Total); // Dismissed records never inflate incident KPIs.
        Assert.Equal(600, result.Incidents.ResolutionTime.AverageSeconds);
        Assert.Equal(7, result.Tasks.Total);
        Assert.Equal(45, result.Tasks.ResponseTime.AverageSeconds); // 180 seconds / four samples, not average of bucket averages.
        Assert.Equal(300, result.Tasks.CompletionTime.AverageSeconds);
        Assert.Equal(new AnalyticsSla(4, 3, 1, 0, 2, 75), result.Tasks.ResponseSla);
        Assert.Equal(new AnalyticsSla(3, 3, 0, 1, 2, 100), result.Tasks.ResolutionSla);
    }

    [Fact]
    public async Task TrendsFillMissingDaysAndZoneViewIncludesEmptyConfiguredZones()
    {
        var service = Service(new(Bucket("EVENT", "ACTIVE", 2, day: 1)));
        var trends = await service.Trends(new(new(2026, 11, 4), new(2026, 11, 6), ZoneId), default);
        Assert.Equal(new[] { 0, 2, 0 }, trends.Days.Select(day => day.Summary.Events.Total));
        var zones = await Service(new()).Zones(new(), default);
        Assert.Equal("Checkout", Assert.Single(zones.Zones).ZoneName);
        Assert.Equal(0, zones.Zones[0].Summary.Tasks.Total);
    }

    [Fact]
    public async Task ReportUsesOneConsistentReadAndKeepsDismissedReconciliation()
    {
        var queries = new Queries(Bucket("INCIDENT", "DISMISSED", 2), Bucket("INCIDENT", "CLOSED", 3));
        var report = await Service(queries).Report(new(new(2026, 11, 5), new(2026, 11, 6), ZoneId), default);
        Assert.Equal(1, queries.Reads);
        Assert.Equal(5, report.Summary.Incidents.Recorded);
        Assert.Equal(3, report.Summary.Incidents.Total);
        Assert.Equal(2, report.Summary.Incidents.Dismissed);
        Assert.Equal(2, report.Days.Length);
        Assert.Equal("Checkout", Assert.Single(report.Zones).ZoneName);
        Assert.Contains(report.Notes, note => note.Contains("DISMISSED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExportProducesCsvXlsxAndPdfWithFiltersNotesAndAudit()
    {
        var queries = new Queries(Bucket("INCIDENT", "DISMISSED"), Bucket("TASK", "VERIFIED", responseSla: "MET", resolutionSla: "MET"));
        var store = Store();
        var current = new MonitoringSetupTests.User("MANAGER");
        var analytics = new ManagerAnalytics(queries, store, current, new Clock(), new(StoreCalendar.Zone(null)));
        var export = new ManagerAnalyticsExport(analytics, new AnalyticsReportRenderer(), store, current, new Clock());
        var query = new AnalyticsQuery(new(2026, 11, 5), new(2026, 11, 6), ZoneId);

        var csv = await export.Generate(query, "csv", default);
        Assert.Equal("text/csv; charset=utf-8", csv.ContentType);
        Assert.Equal(new byte[] { 0xef, 0xbb, 0xbf }, csv.Content[..3]);
        var csvText = System.Text.Encoding.UTF8.GetString(csv.Content);
        Assert.Contains("Incidents excluding dismissed", csvText);
        Assert.Contains(ZoneId.ToString(), csvText);

        var xlsx = await export.Generate(query, "xlsx", default);
        Assert.Equal("PK", System.Text.Encoding.ASCII.GetString(xlsx.Content, 0, 2));
        using (var workbook = new XLWorkbook(new MemoryStream(xlsx.Content)))
            Assert.Equal(new[] { "Summary", "Daily", "Zones", "Staff", "Customers by hour", "Customers by zone", "Notes" }, workbook.Worksheets.Select(sheet => sheet.Name));

        var pdf = await export.Generate(query, "pdf", default);
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(pdf.Content, 0, 5));

        var audits = store.Values.OfType<Supermarket.Domain.AuditLog>().Where(row => row.Action == "EXPORT_ANALYTICS_REPORT").ToArray();
        Assert.Equal(3, audits.Length);
        Assert.All(audits, audit => Assert.Equal("SUCCESS", audit.ResultStatus));
        Assert.All(audits, audit => Assert.DoesNotContain("password", audit.NewValuesJson ?? "", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InvalidExportFormatFailsBeforeReadingOrAuditing()
    {
        var queries = new Queries();
        var store = Store();
        var current = new MonitoringSetupTests.User("MANAGER");
        var analytics = new ManagerAnalytics(queries, store, current, new Clock(), new(StoreCalendar.Zone(null)));
        var export = new ManagerAnalyticsExport(analytics, new AnalyticsReportRenderer(), store, current, new Clock());
        var error = await Assert.ThrowsAsync<AppError>(() => export.Generate(new(), "html", default));
        Assert.Equal("INVALID_REPORT_FORMAT", error.Code);
        Assert.Equal(0, queries.Reads);
        Assert.Empty(store.Values.OfType<Supermarket.Domain.AuditLog>());
    }

    [Fact]
    public async Task TrafficUsesStoreHoursAndKeepsMissingHoursAndSourcesApart()
    {
        var queries = new Queries();
        // Offset 18 h = 18:00 store time on the first day; offset 42 h = 18:00 the next day.
        queries.Measured["LIVE"] = [new(ZoneId, 18, 300, 3000, 300, 600, 270), new(ZoneId, 42, 100, 200, 0, 0), new(ZoneId, 9, 300, 0, 300, 0, 0)];
        queries.Measured["RECORDED"] = [new(ZoneId, 10, 60, 540, 0, 0)];
        var live = await Service(queries).Traffic(new(), "LIVE", default);
        Assert.Equal(new TrafficFigures(400, 8, 2, 270), live.Hours[18].Figures);
        Assert.Equal(new TrafficFigures(300, 0, 0, 0), live.Hours[9].Figures);
        Assert.Equal(new TrafficFigures(0, null, null), live.Hours[10].Figures);
        Assert.Equal(18, live.BusiestHour);
        Assert.Equal(new TrafficFigures(700, 4.6, 1, 270), live.Summary);
        Assert.Equal(live.Summary, Assert.Single(live.Zones).Figures);
        Assert.Equal(live.Hours, live.Zones[0].Hours);
        Assert.Equal(9, (await Service(queries).Traffic(new(), "RECORDED", default)).Summary.AveragePeople);

        Assert.Equal("INVALID_ANALYTICS_QUERY", (await Assert.ThrowsAsync<AppError>(() => Service(queries).Traffic(new(), "ALL", default))).Code);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => Service(queries, "OPERATOR").Traffic(new(), "LIVE", default))).Status);

        var report = await Service(queries).Report(new(), default);
        var csv = System.Text.Encoding.UTF8.GetString(new AnalyticsReportRenderer().Render(report, "csv").Content);
        Assert.Contains("\"Live camera\",\"18:00-19:00\",\"8\",\"2\",\"4.5\"", csv);
        Assert.Contains("\"Live camera\",\"10:00-11:00\",\"No data\",\"\"", csv);
        Assert.Contains("\"Demo video\",\"10:00-11:00\",\"9\"", csv);
        Assert.Single((await Service(new()).Report(new(), default)).Traffic);
    }

    [Fact]
    public async Task AverageWaitDividesTotalWaitByFinishedWaitsAndKeepsSourcesApart()
    {
        var queries = new Queries();
        queries.Finished["LIVE"] = [new(ZoneId, 18, 1, 300, 1, 2, 1), new(ZoneId, 42, 3, 60, 3, 0, 0), new(ZoneId, 9, 0, 0, 0, 1, 0)];
        queries.Finished["RECORDED"] = [new(ZoneId, 18, 1, 900, 1, 0, 0)];
        var live = await Service(queries).Traffic(new(), "LIVE", default);
        // 360 seconds / 4 people, not the average of 300 and 20.
        Assert.Equal((90, 4L, 2L, 1L), (live.Hours[18].Figures.AverageWaitSeconds, live.Hours[18].Figures.FinishedWaits, live.Hours[18].Figures.LeftQueue, live.Hours[18].Figures.LostByCamera));
        Assert.Equal((null, 0L, 1L), (live.Hours[9].Figures.AverageWaitSeconds, live.Hours[9].Figures.FinishedWaits, live.Hours[9].Figures.LeftQueue));
        Assert.Null(live.Hours[10].Figures.FinishedWaits);
        Assert.Equal((90, 3L), (live.Summary.AverageWaitSeconds, live.Summary.LeftQueue));
        Assert.Equal(live.Summary, Assert.Single(live.Zones).Figures);
        Assert.Equal(900, (await Service(queries).Traffic(new(), "RECORDED", default)).Summary.AverageWaitSeconds);
    }

    [Fact]
    public async Task DensityNeedsAZoneAreaAndIsNeverSummedAcrossZones()
    {
        var queries = new Queries();
        queries.Measured["LIVE"] = [new(ZoneId, 18, 300, 1500, 0, 0)];
        var store = Store();
        Assert.Null((await Service(queries, store: store).Traffic(new(), "LIVE", default)).Zones[0].Figures.Density);
        store.Values.OfType<Zone>().Single().AreaM2 = 12;
        var traffic = await Service(queries, store: store).Traffic(new(), "LIVE", default);
        Assert.Equal(0.42, traffic.Zones[0].Figures.Density);
        Assert.Equal(0.42, traffic.Zones[0].Hours[18].Figures.Density);
        Assert.Null(traffic.Zones[0].Hours[10].Figures.Density);
        Assert.Null(traffic.Summary.Density);
    }

    [Fact]
    public async Task StaffFiguresAreListedByNameWithoutInventingMissingRates()
    {
        var queries = new Queries();
        queries.People.AddRange([new(Guid.NewGuid(), "Floor B", "Floor Staff", 4, 4, 3, 5, 300), new(Guid.NewGuid(), "Cashier A", null, 1, 0, 0, 0, 0)]);
        var staff = (await Service(queries).Staff(new(), default)).Staff;
        Assert.Equal(["Cashier A", "Floor B"], staff.Select(person => person.Name));
        Assert.Null(staff[0].OnTimePercent);
        Assert.Equal(new AnalyticsDuration(0, null), staff[0].ResponseTime);
        Assert.Equal(75, staff[1].OnTimePercent);
        Assert.Equal(new AnalyticsDuration(5, 60), staff[1].ResponseTime);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => Service(queries, "OPERATOR").Staff(new(), default))).Status);

        var report = await Service(queries).Report(new(), default);
        var csv = System.Text.Encoding.UTF8.GetString(new AnalyticsReportRenderer().Render(report, "csv").Content);
        Assert.Contains("\"Staff\",\"Floor B\",\"Floor Staff\",\"4\",\"75\",\"60\"", csv);
        Assert.Contains("\"Staff\",\"Cashier A\",\"\",\"1\",\"\",\"\"", csv);
    }

    [Fact]
    public async Task SpreadsheetExportsNeutralizeFormulaLikeZoneNames()
    {
        var report = await Service(new()).Report(new(ZoneId: ZoneId), default);
        report = report with { Zones = [report.Zones[0] with { ZoneName = "=HYPERLINK(\"https://example.invalid\")" }] };
        var renderer = new AnalyticsReportRenderer();
        var csv = System.Text.Encoding.UTF8.GetString(renderer.Render(report, "csv").Content);
        Assert.Contains("'=HYPERLINK", csv);
        using var workbook = new XLWorkbook(new MemoryStream(renderer.Render(report, "xlsx").Content));
        var cell = workbook.Worksheet("Zones").Cell(2, 2);
        Assert.False(cell.HasFormula);
        Assert.True(cell.Style.IncludeQuotePrefix);
    }

    [Fact]
    public async Task CalendarDayBucketsRespectDstChanges()
    {
        var queries = new Queries();
        var calendar = new StoreCalendar(StoreCalendar.Zone("America/New_York"));
        await Service(queries, calendar: calendar).Overview(new(new(2026, 11, 1), new(2026, 11, 2)), default);
        Assert.Equal(TimeSpan.FromHours(25), queries.Window!.DayStartsUtc[1] - queries.Window.DayStartsUtc[0]);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("ADMIN", HttpStatusCode.Forbidden)]
    [InlineData("OPERATOR", HttpStatusCode.Forbidden)]
    [InlineData("STAFF", HttpStatusCode.Forbidden)]
    [InlineData("MANAGER", HttpStatusCode.OK)]
    public async Task HttpRoutesEnforceManagerRoleAndDisableCaching(string? role, HttpStatusCode expected)
    {
        var queries = new Queries();
        await using var baseFactory = new SetupOverviewTests.Factory(Store());
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAnalyticsQueries>(); services.AddSingleton<IAnalyticsQueries>(queries);
            services.RemoveAll<IClock>(); services.AddSingleton<IClock, Clock>();
        }));
        using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);
        foreach (var path in new[] { "overview", "trends", "zones", "export" })
        {
            var response = await client.GetAsync($"/api/manager/analytics/{path}?from=2026-11-05&to=2026-11-06&zoneId={ZoneId}");
            Assert.Equal(expected, response.StatusCode);
            if (expected == HttpStatusCode.OK) Assert.True(response.Headers.CacheControl?.NoStore);
            if (expected == HttpStatusCode.OK && path == "export")
            {
                Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
                Assert.EndsWith(".csv", response.Content.Headers.ContentDisposition?.FileNameStar);
            }
        }
        if (expected == HttpStatusCode.OK) Assert.Equal(ZoneId, queries.Window!.ZoneId);
    }

    [Fact]
    public async Task UnavailableDataRemainsAnHttpErrorRatherThanSuccessfulZeros()
    {
        await using var baseFactory = new SetupOverviewTests.Factory(Store());
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAnalyticsQueries>(); services.AddSingleton<IAnalyticsQueries>(new Queries { Fail = true });
        }));
        using var client = factory.CreateClient(); client.DefaultRequestHeaders.Add("X-Test-Role", "MANAGER");
        var response = await client.GetAsync("/api/manager/analytics/overview");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("ANALYTICS_UNAVAILABLE", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AllAggregationsTranslateToGroupedSqlWithoutTheTaskFeedCap()
    {
        var queries = new Queries(); await Service(queries).Overview(new(), default);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=AnalyticsTranslationOnly;Integrated Security=True;TrustServerCertificate=True").Options);
        var repository = new EfAnalyticsQueries(db);
        var activity = repository.ActivityRows(queries.Window!).ToQueryString();
        Assert.Contains("UNION ALL", repository.ActivityRows(queries.Window!, details: true).ToQueryString());
        Assert.Contains("UNION ALL", activity);
        Assert.DoesNotContain(Guid.Empty.ToString(), activity);
        Assert.Contains("DISMISSED", activity);
        foreach (var sql in new[] { repository.Events(queries.Window!).ToQueryString(), repository.Incidents(queries.Window!).ToQueryString(), repository.Tasks(queries.Window!).ToQueryString() })
        {
            Assert.Contains("GROUP BY", sql);
            Assert.Contains("SUM(", sql);
            Assert.Contains("WHERE", sql);
            Assert.Contains("CASE", sql);
            Assert.DoesNotContain("TOP(", sql);
        }
    }

    [Fact]
    public async Task MaximumRangeUsesSqlServerCompatibleCaseDepth()
    {
        var queries = new Queries();
        await Service(queries).Overview(new(new DateOnly(2026, 11, 6).AddDays(-92), new(2026, 11, 6)), default);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=localhost;Database=AnalyticsTranslationOnly;Integrated Security=True;TrustServerCertificate=True").Options);
        var sql = new EfAnalyticsQueries(db).Tasks(queries.Window!).ToQueryString();
        var depth = 0; var maximum = 0;
        foreach (System.Text.RegularExpressions.Match token in System.Text.RegularExpressions.Regex.Matches(sql, @"\b(CASE|END)\b"))
        {
            depth += token.Value == "CASE" ? 1 : -1;
            maximum = Math.Max(maximum, depth);
        }
        Assert.InRange(maximum, 1, 10);
        Assert.Equal(0, depth);
    }

    [Fact]
    public async Task SwaggerDefinesAnalyticsQueryAndResponseContracts()
    {
        await using var baseFactory = new SetupOverviewTests.Factory(Store());
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Swagger:Enabled"] = "true" })));
        using var client = factory.CreateClient();
        var json = await client.GetStringAsync("/swagger/v1/swagger.json");
        using var document = System.Text.Json.JsonDocument.Parse(json);
        foreach (var path in new[] { "overview", "trends", "zones" })
        {
            var operation = document.RootElement.GetProperty("paths").GetProperty($"/api/manager/analytics/{path}").GetProperty("get");
            Assert.Equal(new[] { "From", "To", "ZoneId" }, operation.GetProperty("parameters").EnumerateArray()
                .Select(parameter => parameter.GetProperty("name").GetString()).ToArray());
            Assert.True(operation.GetProperty("responses").TryGetProperty("200", out _));
        }
        var export = document.RootElement.GetProperty("paths").GetProperty("/api/manager/analytics/export").GetProperty("get");
        Assert.Equal(new[] { "From", "To", "ZoneId", "format" }, export.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()).ToArray());
        Assert.True(export.GetProperty("responses").TryGetProperty("200", out _));
    }
}
