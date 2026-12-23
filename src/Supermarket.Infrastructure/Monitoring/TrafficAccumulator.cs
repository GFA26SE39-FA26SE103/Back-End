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
    }

    private readonly Dictionary<Guid, Totals> zones = [];
    private DateTime start;
    private long lastSecond = -1;
    private string? configuration;

    internal TrafficSample[] Observe(MonitoringCameraSnapshot snapshot, AiMeasurementBatch batch)
    {
        if (snapshot.Connection.SourceType != "LIVE" || batch.ConfigurationFingerprint != snapshot.Fingerprint) return [];
        var second = batch.CapturedAt.Ticks / TimeSpan.TicksPerSecond;
        if (second <= lastSecond) return [];
        lastSecond = second;
        var bucket = new DateTime(second / 300 * 300 * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        TrafficSample[] completed = [];
        if (start != bucket || configuration != snapshot.Fingerprint)
        {
            if (bucket > start)
                completed = zones.Select(x => new TrafficSample(x.Key, "", start, x.Value.Seconds,
                    x.Value.People, x.Value.Queue, snapshot.CameraId, configuration!)).ToArray();
            zones.Clear();
            start = bucket;
            configuration = snapshot.Fingerprint;
        }
        var lanes = (snapshot.CheckoutMappings ?? []).Where(m => m.IsQueueSource).ToLookup(m => m.ZoneId);
        foreach (var zone in snapshot.Zones.Where(z => z.IssueCode == null && !lanes.Contains(z.ZoneId)).DistinctBy(z => z.ZoneId))
        {
            var m = batch.Zones.FirstOrDefault(x => x.ZoneId == zone.ZoneId && x.ConfigId == zone.ConfigId
                && x.ConfigVersion == zone.ConfigVersion);
            if (m is null || m.PeopleCount < 0) continue;
            Add(zone.ZoneId, m.PeopleCount, null);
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
            Add(group.Key, lane.LanePeopleCount.Value, lane.QueueCount);
        }
        return completed;

        void Add(Guid id, int people, int? queue)
        {
            if (!zones.TryGetValue(id, out var value)) zones[id] = value = new();
            value.Seconds++;
            value.People += people;
            value.Queue += queue;
        }
    }

    internal static async Task Save(IServiceProvider services, TrafficSample[] completed, CancellationToken ct)
    {
        if (completed.Length == 0 || services.GetService<AppDbContext>() is not { } db) return;
        try
        {
            foreach (var row in completed)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT dbo.TrafficMetricBucket(zone_id,bucket_utc,camera_id,configuration_key,observed_seconds,people_seconds,queue_seconds)
                    SELECT {row.ZoneId},{row.BucketUtc},{row.CameraId},{row.ConfigurationKey},{row.ObservedSeconds},{row.PeopleSeconds},{row.QueueSeconds}
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.TrafficMetricBucket WITH (UPDLOCK,HOLDLOCK)
                        WHERE zone_id={row.ZoneId} AND bucket_utc={row.BucketUtc} AND camera_id={row.CameraId})
                    """, ct);
        }
        catch (System.Data.Common.DbException e) when (!ct.IsCancellationRequested)
        {
            services.GetService<ILogger<TrafficAccumulator>>()?.LogWarning(e, "Traffic history unavailable for completed interval");
        }
    }
}
