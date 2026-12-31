using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Monitoring;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class CrowdHeatmapTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Version = Now.AddDays(-1);

    [Fact]
    public async Task ColoursByAverageDensityInsideTheSavedWindow()
    {
        var w = new World(); w.Save(60, "0.2", "0.5", "1");
        var zone = w.AddZone(area: 10); w.Running(zone, people: 9);
        w.History.Record(zone.ZoneId, Version, Now.AddSeconds(-61), 500); // Older than the window.
        w.History.Record(zone.ZoneId, Version, Now.AddSeconds(-20), 3);
        w.History.Record(zone.ZoneId, Version, Now.AddSeconds(-20).AddMilliseconds(300), 90); // Same second counts once.
        w.History.Record(zone.ZoneId, Version, Now, 9);

        var row = Assert.Single((await w.Heatmap.Floor(w.Floor.FloorId, default)).Zones);
        Assert.Equal((9L, 6d, 0.6m, "HIGH"), (row.PeopleCount, row.AveragePeople, row.Density, row.Level));

        w.Save(10, "0.2", "0.5", "0.9"); // A shorter window and lower limit apply to the next read.
        row = Assert.Single((await w.Heatmap.Floor(w.Floor.FloorId, default)).Zones);
        Assert.Equal((9d, 0.9m, "VERY_HIGH"), (row.AveragePeople, row.Density, row.Level));
    }

    [Fact]
    public async Task MissingSignalAreaOrSettingsNeverBecomeZeroOrAColour()
    {
        var w = new World(); w.Save(60, "0.2", "0.5", "1");
        var stale = w.AddZone(area: 10); w.Running(stale, 4, isStale: true); w.History.Record(stale.ZoneId, Version, Now, 4);
        var noArea = w.AddZone(area: null); w.Running(noArea, 4); w.History.Record(noArea.ZoneId, Version, Now, 4);
        var empty = w.AddZone(area: 10); w.Running(empty, 0); w.History.Record(empty.ZoneId, Version, Now, 0);
        var unmapped = w.AddZone(area: 10);

        var rows = (await w.Heatmap.Floor(w.Floor.FloorId, default)).Zones.ToDictionary(z => z.ZoneId);
        Assert.Equal(new(stale.ZoneId, null, null, null, null), rows[stale.ZoneId]);
        Assert.Equal(new(noArea.ZoneId, 4, 4, null, null), rows[noArea.ZoneId]);
        Assert.Equal(new(empty.ZoneId, 0, 0, 0, "LOW"), rows[empty.ZoneId]);
        Assert.Equal(new(unmapped.ZoneId, null, null, null, null), rows[unmapped.ZoneId]);

        w.Store.Values.RemoveAll(v => v is SystemSetting);
        var view = await w.Heatmap.Floor(w.Floor.FloorId, default);
        Assert.Null(view.Settings);
        Assert.Equal(new(empty.ZoneId, 0, null, null, null), view.Zones.Single(z => z.ZoneId == empty.ZoneId));
    }

    [Fact]
    public async Task CheckoutZoneUsesItsLaneCount()
    {
        var w = new World(); w.Save(60, "0.2", "0.5", "1");
        var zone = w.AddZone(area: 10); w.Running(zone, people: 50);
        w.Checkouts[zone.ZoneId] = new(zone.ZoneId, Guid.NewGuid(), Version, Now, "READY", null, 2, 1, 2, false, [], [], LanePeopleCount: 3);
        w.History.Record(zone.ZoneId, Version, Now, 3);
        var row = Assert.Single((await w.Heatmap.Floor(w.Floor.FloorId, default)).Zones);
        Assert.Equal((3L, 0.3m, "MEDIUM"), (row.PeopleCount, row.Density, row.Level));
    }

    [Fact]
    public void ChangedZoneConfigurationStartsANewAverage()
    {
        var history = new ZoneCrowdHistory(new Clock(Now)); var zone = Guid.NewGuid();
        history.Record(zone, Version, Now.AddSeconds(-1), 100);
        history.Record(zone, Now, Now, 2);
        Assert.Equal(2, history.Average(zone, 60));
        history.Clear();
        Assert.Null(history.Average(zone, 60));
    }

    [Fact]
    public async Task RunningCameraFeedsTheHistory()
    {
        var h = new MonitoringSetupTests.Harness(); h.AddRule(); h.Configuration.Status = "ACTIVE";
        var clock = new Clock(Now); var history = new ZoneCrowdHistory(clock); var ai = new Ai();
        var services = new ServiceCollection().AddSingleton<ISetupStore>(h.Store).AddSingleton<IClock>(clock).AddSingleton<IAiMonitoringClient>(ai)
            .AddSingleton<IMonitoringIncidentQueries>(new Queries()).AddSingleton<ICheckoutEventHistory>(new MonitoringIncidentWriterTests.EventHistory(h.Store))
            .AddScoped<IMonitoringSnapshotReader, MonitoringSnapshotReader>().AddScoped<MonitoringIncidentWriter>();
        using var provider = services.BuildServiceProvider();
        var coordinator = new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MonitoringWorkerOptions()), clock, crowd: history);
        var snapshot = Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default)); var z = snapshot.Zones[0];
        ai.Batches = [Batch(1, Now.AddSeconds(-1), 2), Batch(2, Now, 4)];
        await coordinator.Tick(default);
        Assert.Equal(3, history.Average(z.ZoneId, 60));
        await coordinator.Shutdown(default);
        Assert.Null(history.Average(z.ZoneId, 60));

        AiMeasurementBatch Batch(long sequence, DateTime at, int people) => new(1, ai.Session, ai.Session, sequence, at, sequence * 1000,
            snapshot.Fingerprint, [new(z.ZoneId, z.ConfigId, z.ConfigVersion, people, 0)]);
    }

    [Fact]
    public async Task AdminSavesSettingsWithAuditAndConflictCheck()
    {
        var w = new World(role: "ADMIN");
        Assert.Equal(new(null, null), await w.Settings.Get(default));
        var saved = await w.Settings.Update(new(60, 0.2m, 0.5m, 1m, null), default);
        var read = await w.Settings.Get(default);
        Assert.Equal(new CrowdHeatmapParameters(60, 0.2m, 0.5m, 1m), read.Values);
        Assert.Equal(saved.Values, read.Values);
        Assert.Equal(4, w.Store.Values.OfType<SystemSetting>().Count());
        Assert.Equal("UPDATE_CROWD_HEATMAP_SETTINGS", Assert.Single(w.Store.Values.OfType<AuditLog>()).Action);
        Assert.Equal("SETTINGS_CHANGED", (await Assert.ThrowsAsync<AppError>(() => w.Settings.Update(new(30, 0.2m, 0.5m, 1m, null), default))).Code);
        Assert.Equal(30, (await w.Settings.Update(new(30, 0.2m, 0.5m, 1m, read.UpdatedAt), default)).Values!.WindowSeconds);
        Assert.Equal(4, w.Store.Values.OfType<SystemSetting>().Count());
    }

    [Theory]
    [InlineData(9, "0.2", "0.5", "1")]
    [InlineData(601, "0.2", "0.5", "1")]
    [InlineData(60, "0", "0.5", "1")]
    [InlineData(60, "0.5", "0.5", "1")]
    [InlineData(60, "0.2", "1", "0.5")]
    [InlineData(60, "0.2", "0.5", "100.01")]
    [InlineData(60, "0.205", "0.5", "1")]
    public async Task InvalidSettingsAreRejected(int window, string medium, string high, string veryHigh)
    {
        var w = new World(role: "ADMIN");
        var error = await Assert.ThrowsAsync<AppError>(() => w.Settings.Update(new(window, D(medium), D(high), D(veryHigh), null), default));
        Assert.Equal(("CROWD_HEATMAP_SETTINGS_INVALID", 422), (error.Code, error.Status));
        Assert.Empty(w.Store.Values.OfType<SystemSetting>());
        static decimal D(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task RolesAreEnforced()
    {
        var manager = new World(role: "MANAGER"); var operatorUser = new World();
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => manager.Heatmap.Floor(manager.Floor.FloorId, default))).Code);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => operatorUser.Settings.Get(default))).Code);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => operatorUser.Settings.Update(new(60, 0.2m, 0.5m, 1m, null), default))).Code);
    }

    private sealed class World : IMonitoringRuntimeState, ICheckoutRuntimeState
    {
        private readonly Current user;
        private readonly Clock clock = new(Now);
        private readonly Dictionary<Guid, MonitoringCameraRuntimeView> cameras = [];
        public MonitoringSetupTests.MemoryStore Store { get; } = new();
        public Floor Floor { get; } = new() { FloorId = Guid.NewGuid() };
        public ZoneCrowdHistory History { get; }
        public Dictionary<Guid, CheckoutZoneRuntimeView> Checkouts { get; } = [];
        public CrowdHeatmap Heatmap => new(Store, user, clock, this, this, History);
        public CrowdHeatmapSettings Settings => new(Store, user, clock);
        public World(string role = "OPERATOR") { user = new(Guid.NewGuid(), role); History = new(clock); Store.Values.Add(Floor); }

        public Zone AddZone(decimal? area)
        {
            var zone = new Zone { ZoneId = Guid.NewGuid(), FloorId = Floor.FloorId, Name = "Zone", AreaM2 = area };
            Store.Values.Add(zone); return zone;
        }
        public void Running(Zone zone, int people, bool isStale = false)
        {
            var camera = Guid.NewGuid();
            Store.Values.Add(new CameraZoneMapping { CameraId = camera, ZoneId = zone.ZoneId, Status = "ACTIVE" });
            cameras[camera] = new(camera, "RUNNING", "", null, "LIVE", null, null, Now, isStale, null,
                [new(zone.ZoneId, zone.Name, null, Version, "ACTIVE", 0.5m, people, 0, [], null)]);
        }
        public void Save(int window, params string[] densities)
        {
            Store.Values.RemoveAll(v => v is SystemSetting);
            foreach (var (key, value) in CrowdHeatmapSettingKeys.All.Zip([window.ToString(), .. densities]))
                Store.Values.Add(new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = key, SettingValue = value, UpdatedAt = Now });
        }
        MonitoringCameraRuntimeView? IMonitoringRuntimeState.Get(Guid cameraId) => cameras.GetValueOrDefault(cameraId);
        CheckoutZoneRuntimeView? ICheckoutRuntimeState.Get(Guid zoneId) => Checkouts.GetValueOrDefault(zoneId);
    }

    private sealed class Ai : IAiMonitoringClient
    {
        public readonly Guid Session = Guid.NewGuid();
        public AiMeasurementBatch[] Batches = [];
        public Task<AiPreviewStatusView> Start(MonitoringCameraSnapshot s, Guid owner, CancellationToken ct)
            => Task.FromResult(new AiPreviewStatusView(s.CameraId, "LIVE", null, Now, 0, null, Session, "MONITORING", s.Fingerprint));
        public Task<AiMeasurementPage> Read(Guid camera, Guid owner, Guid? session, long after, int limit, CancellationToken ct)
            => Task.FromResult(new AiMeasurementPage(1, Session, 1, Batches.Length, false, Batches.Where(b => b.Sequence > after).ToArray(), "LIVE", null));
        public Task Stop(Guid camera, Guid owner, CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class Queries : IMonitoringIncidentQueries
    {
        public Task EnsureSchema(CancellationToken ct) => Task.CompletedTask;
        public Task<IncidentFeedView> PageForCamera(Guid c, IncidentFeedQuery q, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed record Current(Guid UserId, string Role) : ICurrentUser;
    private sealed record Clock(DateTime UtcNow) : IClock;
}
