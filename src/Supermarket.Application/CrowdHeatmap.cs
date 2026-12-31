using System.Globalization;
using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>Accepted ranges only; the values themselves are saved in SystemSetting and edited by Admin.</summary>
public static class CrowdHeatmapPolicy
{
    public const int MinWindowSeconds = 10, MaxWindowSeconds = 600;
    public const decimal MinDensity = 0.01m, MaxDensity = 100m;
}

public static class CrowdHeatmapSettingKeys
{
    public const string WindowSeconds = "crowd_heatmap.window_seconds";
    public const string MediumDensity = "crowd_heatmap.medium_density";
    public const string HighDensity = "crowd_heatmap.high_density";
    public const string VeryHighDensity = "crowd_heatmap.very_high_density";
    public static readonly string[] All = [WindowSeconds, MediumDensity, HighDensity, VeryHighDensity];
}

/// <summary>Averaging window and the density (people per m²) from which each colour level starts.</summary>
public sealed record CrowdHeatmapParameters(int WindowSeconds, decimal MediumDensity, decimal HighDensity, decimal VeryHighDensity)
{
    public bool Valid => WindowSeconds is >= CrowdHeatmapPolicy.MinWindowSeconds and <= CrowdHeatmapPolicy.MaxWindowSeconds
        && MediumDensity >= CrowdHeatmapPolicy.MinDensity && HighDensity > MediumDensity && VeryHighDensity > HighDensity
        && VeryHighDensity <= CrowdHeatmapPolicy.MaxDensity
        && new[] { MediumDensity, HighDensity, VeryHighDensity }.All(value => decimal.Round(value, 2) == value);

    public string Level(decimal density) => density >= VeryHighDensity ? "VERY_HIGH" : density >= HighDensity ? "HIGH"
        : density >= MediumDensity ? "MEDIUM" : "LOW";
}

/// <summary>Values is null until complete, valid settings are saved.</summary>
public sealed record CrowdHeatmapSettingsView(CrowdHeatmapParameters? Values, DateTime? UpdatedAt);
public sealed record UpdateCrowdHeatmapSettingsRequest(int WindowSeconds, decimal MediumDensity, decimal HighDensity,
    decimal VeryHighDensity, DateTime? ExpectedUpdatedAt);

public sealed class CrowdHeatmapSettings(ISetupStore store, ICurrentUser current, IClock clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<CrowdHeatmapSettingsView> Get(CancellationToken ct)
    {
        UseCase.Admin(current);
        return await Read(store, ct);
    }

    public async Task<CrowdHeatmapSettingsView> Update(UpdateCrowdHeatmapSettingsRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        var requested = new CrowdHeatmapParameters(request.WindowSeconds, request.MediumDensity, request.HighDensity, request.VeryHighDensity);
        if (!requested.Valid)
            throw new ApplicationException("CROWD_HEATMAP_SETTINGS_INVALID",
                $"Averaging time must be {CrowdHeatmapPolicy.MinWindowSeconds}-{CrowdHeatmapPolicy.MaxWindowSeconds} s. "
                + "Densities must increase from Medium to Very high, with at most two decimals.", 422);
        return await store.Transaction(async () =>
        {
            var rows = await Rows(store, ct);
            var before = View(rows);
            if (request.ExpectedUpdatedAt?.ToUniversalTime() != before.UpdatedAt?.ToUniversalTime())
                throw new ApplicationException("SETTINGS_CHANGED", "Heatmap settings changed; reload before saving.");
            var time = clock.UtcNow;
            // The column keeps milliseconds; returning more digits would make the next save look stale.
            var now = time.AddTicks(-(time.Ticks % TimeSpan.TicksPerMillisecond));
            foreach (var (key, value, type) in new[]
            {
                (CrowdHeatmapSettingKeys.WindowSeconds, Text(requested.WindowSeconds), "INTEGER"),
                (CrowdHeatmapSettingKeys.MediumDensity, Text(requested.MediumDensity), "DECIMAL"),
                (CrowdHeatmapSettingKeys.HighDensity, Text(requested.HighDensity), "DECIMAL"),
                (CrowdHeatmapSettingKeys.VeryHighDensity, Text(requested.VeryHighDensity), "DECIMAL")
            })
            {
                var row = rows.SingleOrDefault(r => r.SettingKey == key);
                var isNew = row is null;
                row ??= new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = key };
                row.SettingValue = value;
                row.ValueType = type;
                row.UpdatedByUserId = current.UserId;
                row.UpdatedAt = now;
                if (isNew) await store.Add(row, ct);
                else await store.Update(row, ct);
            }
            await store.Add(new AuditLog
            {
                AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "UPDATE_CROWD_HEATMAP_SETTINGS",
                EntityType = "SystemSetting", OldValuesJson = JsonSerializer.Serialize(before.Values, Json),
                NewValuesJson = JsonSerializer.Serialize(requested, Json), CreatedAt = now, ResultStatus = "SUCCESS"
            }, ct);
            return new CrowdHeatmapSettingsView(requested, now);
        }, ct);
    }

    internal static async Task<CrowdHeatmapSettingsView> Read(ISetupStore store, CancellationToken ct) => View(await Rows(store, ct));

    private static Task<List<SystemSetting>> Rows(ISetupStore store, CancellationToken ct)
        => store.List<SystemSetting>(s => CrowdHeatmapSettingKeys.All.Contains(s.SettingKey), ct);

    private static CrowdHeatmapSettingsView View(List<SystemSetting> rows)
    {
        string? Value(string key) => rows.SingleOrDefault(r => r.SettingKey == key)?.SettingValue;
        decimal? Density(string key) => decimal.TryParse(Value(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
        var saved = int.TryParse(Value(CrowdHeatmapSettingKeys.WindowSeconds), NumberStyles.Integer, CultureInfo.InvariantCulture, out var window)
            && Density(CrowdHeatmapSettingKeys.MediumDensity) is { } medium && Density(CrowdHeatmapSettingKeys.HighDensity) is { } high
            && Density(CrowdHeatmapSettingKeys.VeryHighDensity) is { } veryHigh
            ? new CrowdHeatmapParameters(window, medium, high, veryHigh) : null;
        return new(saved is { Valid: true } ? saved : null, rows.Count == 0 ? null : rows.Max(r => r.UpdatedAt));
    }

    private static string Text(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);
}

/// <summary>PeopleCount is null when no camera measures the Zone now, never zero. Density and Level also need the Zone area.</summary>
public sealed record CrowdHeatmapZone(Guid ZoneId, long? PeopleCount, double? AveragePeople, decimal? Density, string? Level);
public sealed record CrowdHeatmapView(DateTime GeneratedAt, CrowdHeatmapParameters? Settings, CrowdHeatmapZone[] Zones);

/// <summary>How crowded each Zone of a floor is right now. Counts come from the running monitoring sessions, not from the database.</summary>
public sealed class CrowdHeatmap(ISetupStore store, ICurrentUser current, IClock clock, IMonitoringRuntimeState cameras,
    ICheckoutRuntimeState checkouts, ZoneCrowdHistory history)
{
    public async Task<CrowdHeatmapView> Floor(Guid floorId, CancellationToken ct)
    {
        UseCase.LiveView(current);
        UseCase.Found(await store.Find<Floor>(floorId, ct));
        var zones = await store.List<Zone>(z => z.FloorId == floorId && z.Status == "ACTIVE", ct);
        var ids = zones.Select(z => z.ZoneId).ToArray();
        var sources = (await store.List<CameraZoneMapping>(m => ids.Contains(m.ZoneId) && m.Status == "ACTIVE", ct))
            .ToLookup(m => m.ZoneId, m => m.CameraId);
        var settings = (await CrowdHeatmapSettings.Read(store, ct)).Values;
        return new(clock.UtcNow, settings, zones.OrderBy(z => z.Name).ThenBy(z => z.ZoneId).Select(zone =>
        {
            // A checkout Zone is counted by its lanes; every other Zone by its camera.
            var people = checkouts.Get(zone.ZoneId) is { } checkout ? checkout.LanePeopleCount : CameraCount(zone.ZoneId, sources[zone.ZoneId]);
            var average = people is null || settings is null ? null : history.Average(zone.ZoneId, settings.WindowSeconds);
            decimal? density = average is { } value && zone.AreaM2 is { } area and > 0 ? decimal.Round((decimal)value / area, 2) : null;
            return new CrowdHeatmapZone(zone.ZoneId, people, average is { } mean ? Math.Round(mean, 1) : null, density,
                density is { } measured ? settings!.Level(measured) : null);
        }).ToArray());
    }

    private long? CameraCount(Guid zoneId, IEnumerable<Guid> cameraIds) => cameraIds.Distinct().Select(cameras.Get)
        .Where(view => view is { State: "RUNNING", IsStale: false })
        .Select(view => (long?)view!.Zones.SingleOrDefault(z => z.ZoneId == zoneId)?.PeopleCount)
        .FirstOrDefault(count => count is not null);
}
