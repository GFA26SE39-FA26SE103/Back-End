using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Supermarket.Application;
using AppDbContext = Supermarket.Infrastructure.Persistence.Scaffolded.AppDbContext;

namespace Supermarket.Infrastructure.Monitoring;

// Per camera job. Sample once per UTC second, never interpolate through gaps or persist frames.
internal sealed class TrafficAccumulator
{
    private sealed class Totals
    {
        public int Seconds;
        public long People;
        public long? Queue = 0;
        public int? MaxWait;
    }

    private readonly Dictionary<Guid, Totals> zones = [];
    private DateTime start;
    private long lastSecond = -1;
    private string? configuration;
    private string source = TrafficSource.Live;
    private Guid camera;

    internal TrafficSample[] Observe(MonitoringCameraSnapshot snapshot, AiMeasurementBatch batch)
    {
        var type = snapshot.Connection.SourceType;
        if (type is not (TrafficSource.Live or TrafficSource.Recorded) || batch.ConfigurationFingerprint != snapshot.Fingerprint) return [];
        var second = batch.CapturedAt.Ticks / TimeSpan.TicksPerSecond;
        if (second <= lastSecond) return [];
        lastSecond = second;
        var bucket = new DateTime(second / 300 * 300 * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        TrafficSample[] completed = [];
        if (start != bucket || configuration != snapshot.Fingerprint || source != type)
        {
            if (bucket > start || source == TrafficSource.Recorded) completed = Take();
            zones.Clear();
            start = bucket;
            configuration = snapshot.Fingerprint;
            source = type;
            camera = snapshot.CameraId;
        }
        var lanes = (snapshot.CheckoutMappings ?? []).Where(m => m.IsQueueSource).ToLookup(m => m.ZoneId);
        foreach (var zone in snapshot.Zones.Where(z => z.IssueCode == null && !lanes.Contains(z.ZoneId)).DistinctBy(z => z.ZoneId))
        {
            var m = batch.Zones.FirstOrDefault(x => x.ZoneId == zone.ZoneId && x.ConfigId == zone.ConfigId
                && x.ConfigVersion == zone.ConfigVersion);
            if (m is null || m.PeopleCount < 0) continue;
            Add(zone.ZoneId, m.PeopleCount, null, null);
        }
        // Only compare a single mapped lane per zone. Multi-lane aggregates require synchronized counters.
        foreach (var group in lanes)
        {
            if (group.Count() != 1) continue;
            var mapping = group.First();
            if (mapping.IssueCode != null) continue;
            var lane = batch.Checkouts?.FirstOrDefault(o => o.MappingId == mapping.MappingId && o.Usable
                && o.CounterId == mapping.CounterId && o.MappingVersion == mapping.MappingVersion
                && o.ConfigId == mapping.ConfigId && o.ConfigVersion == mapping.ConfigVersion);
            if (lane?.QueueCount is not >= 0 || lane.LanePeopleCount is not >= 0) continue;
            Add(group.Key, lane.LanePeopleCount.Value, lane.QueueCount, lane.MaxWaitSeconds is >= 0 and <= 86400 ? (int)Math.Round(lane.MaxWaitSeconds.Value) : null);
        }
        return completed;

        void Add(Guid id, int people, int? queue, int? wait)
        {
            if (!zones.TryGetValue(id, out var value)) zones[id] = value = new();
            value.Seconds++;
            value.People += people;
            value.Queue += queue;
            if (wait is not null && !(value.MaxWait >= wait)) value.MaxWait = wait;
        }
    }

    /// <summary>A recorded video ends inside an interval, so its last part is kept. Partial live intervals stay discarded.</summary>
    internal TrafficSample[] Flush() => source == TrafficSource.Recorded ? Take() : [];

    private TrafficSample[] Take()
    {
        var rows = zones.Select(x => new TrafficSample(x.Key, "", start, x.Value.Seconds,
            x.Value.People, x.Value.Queue, camera, configuration!, source, x.Value.MaxWait)).ToArray();
        zones.Clear();
        return rows;
    }

    internal static async Task Save(IServiceProvider services, TrafficSample[] completed, CancellationToken ct)
    {
        if (completed.Length == 0 || services.GetService<AppDbContext>() is not { } db) return;
        try
        {
            foreach (var row in completed)
            {
                // A replay can fall in the interval of the previous run: different seconds, so add them.
                if (row.SourceType == TrafficSource.Recorded && await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE dbo.TrafficMetricBucket SET observed_seconds+={row.ObservedSeconds}, people_seconds+={row.PeopleSeconds},
                        queue_seconds+={row.QueueSeconds},
                        max_wait_seconds=CASE WHEN max_wait_seconds>={row.MaxWaitSeconds} THEN max_wait_seconds ELSE COALESCE({row.MaxWaitSeconds},max_wait_seconds) END,
                        configuration_key={row.ConfigurationKey}
                    WHERE zone_id={row.ZoneId} AND bucket_utc={row.BucketUtc} AND camera_id={row.CameraId}
                        AND source_type={row.SourceType} AND observed_seconds+{row.ObservedSeconds} <= 300
                    """, ct) > 0) continue;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT dbo.TrafficMetricBucket(zone_id,bucket_utc,camera_id,configuration_key,observed_seconds,people_seconds,queue_seconds,max_wait_seconds,source_type)
                    SELECT {row.ZoneId},{row.BucketUtc},{row.CameraId},{row.ConfigurationKey},{row.ObservedSeconds},{row.PeopleSeconds},{row.QueueSeconds},{row.MaxWaitSeconds},{row.SourceType}
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.TrafficMetricBucket WITH (UPDLOCK,HOLDLOCK)
                        WHERE zone_id={row.ZoneId} AND bucket_utc={row.BucketUtc} AND camera_id={row.CameraId} AND source_type={row.SourceType})
                    """, ct);
            }
        }
        catch (System.Data.Common.DbException e) when (!ct.IsCancellationRequested)
        {
            services.GetService<ILogger<TrafficAccumulator>>()?.LogWarning(e, "Traffic history unavailable for completed interval");
        }
    }
}
