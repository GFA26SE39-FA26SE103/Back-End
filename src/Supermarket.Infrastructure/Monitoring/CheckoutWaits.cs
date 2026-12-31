using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Supermarket.Application;
using AppDbContext = Supermarket.Infrastructure.Persistence.Scaffolded.AppDbContext;

namespace Supermarket.Infrastructure.Monitoring;

internal sealed record CheckoutWaitSample(Guid CounterId, DateTime BucketUtc, Guid CameraId, string SourceType,
    int ObservedSeconds, int FinishedWaits, int TotalWaitSeconds, int Served, int Left, int Lost);

/// <summary>Per camera job: five-minute totals of each counter for Manager Analytics. Follows <see cref="TrafficAccumulator"/>.</summary>
internal sealed class CheckoutWaitAccumulator
{
    internal const int IntervalSeconds = 300;
    private sealed class Totals
    {
        public int Seconds, Finished, Served, Left, Lost;
        public double Wait;
    }

    private readonly Dictionary<Guid, Totals> counters = [];
    private DateTime start;
    private long lastSecond = -1;
    private Guid session;
    private long sequence;
    private string source = TrafficSource.Live;
    private Guid camera;

    internal static DateTime Interval(DateTime at) => new(at.Ticks - at.Ticks % (IntervalSeconds * TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    internal static bool Measured(AiCheckoutObservation? value) => value is { Usable: true, FinishedWaits: not null };

    internal CheckoutWaitSample[] Observe(MonitoringCameraSnapshot snapshot, AiMeasurementBatch batch, bool cameraUsable)
    {
        var type = snapshot.Connection.SourceType;
        if (type is not (TrafficSource.Live or TrafficSource.Recorded) || batch.ConfigurationFingerprint != snapshot.Fingerprint
            || batch.SessionId == session && batch.Sequence <= sequence) return [];
        (session, sequence) = (batch.SessionId, batch.Sequence);
        var bucket = Interval(batch.CapturedAt);
        CheckoutWaitSample[] completed = [];
        if (start != bucket || source != type)
        {
            if (bucket > start || source == TrafficSource.Recorded) completed = Take();
            counters.Clear();
            (start, source, camera) = (bucket, type, snapshot.CameraId);
        }
        if (!cameraUsable) return completed;
        // Seconds are sampled once, but an outcome counts in whichever frame reports it.
        var second = batch.CapturedAt.Ticks / TimeSpan.TicksPerSecond;
        var sampled = second > lastSecond;
        if (sampled) lastSecond = second;
        foreach (var mapping in (snapshot.CheckoutMappings ?? []).Where(m => m.IsQueueSource && m.IssueCode == null))
        {
            var seen = batch.Checkouts?.FirstOrDefault(o => o.MappingId == mapping.MappingId && o.CounterId == mapping.CounterId
                && o.MappingVersion == mapping.MappingVersion && o.ConfigId == mapping.ConfigId && o.ConfigVersion == mapping.ConfigVersion);
            if (!Measured(seen)) continue;
            if (!counters.TryGetValue(mapping.CounterId, out var value)) counters[mapping.CounterId] = value = new();
            if (sampled) value.Seconds++;
            value.Finished += seen!.FinishedWaits!.Length;
            value.Wait += seen.FinishedWaits.Sum();
            value.Served += seen.ServedCount ?? 0;
            value.Left += seen.LeftCount ?? 0;
            value.Lost += seen.LostCount ?? 0;
        }
        return completed;
    }

    /// <summary>A recorded video ends inside an interval, so its last part is kept. Partial live intervals stay discarded.</summary>
    internal CheckoutWaitSample[] Flush() => source == TrafficSource.Recorded ? Take() : [];

    private CheckoutWaitSample[] Take()
    {
        var rows = counters.Where(x => x.Value.Seconds > 0).Select(x => new CheckoutWaitSample(x.Key, start, camera, source,
            x.Value.Seconds, x.Value.Finished, (int)Math.Round(x.Value.Wait), x.Value.Served, x.Value.Left, x.Value.Lost)).ToArray();
        counters.Clear();
        return rows;
    }

    internal static async Task Save(IServiceProvider services, CheckoutWaitSample[] completed, CancellationToken ct)
    {
        if (completed.Length == 0 || services.GetService<AppDbContext>() is not { } db) return;
        try
        {
            foreach (var row in completed)
            {
                // A replay can fall in the interval of the previous run: different seconds, so add them.
                if (row.SourceType == TrafficSource.Recorded && await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE dbo.CheckoutMetricBucket SET observed_seconds+={row.ObservedSeconds}, finished_waits+={row.FinishedWaits},
                        total_wait_seconds+={row.TotalWaitSeconds}, served_count+={row.Served}, left_count+={row.Left}, lost_count+={row.Lost}
                    WHERE checkout_counter_id={row.CounterId} AND bucket_utc={row.BucketUtc} AND camera_id={row.CameraId}
                        AND source_type={row.SourceType} AND observed_seconds+{row.ObservedSeconds} <= {IntervalSeconds}
                    """, ct) > 0) continue;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT dbo.CheckoutMetricBucket(checkout_counter_id,bucket_utc,camera_id,source_type,observed_seconds,
                        finished_waits,total_wait_seconds,served_count,left_count,lost_count)
                    SELECT {row.CounterId},{row.BucketUtc},{row.CameraId},{row.SourceType},{row.ObservedSeconds},
                        {row.FinishedWaits},{row.TotalWaitSeconds},{row.Served},{row.Left},{row.Lost}
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.CheckoutMetricBucket WITH (UPDLOCK,HOLDLOCK)
                        WHERE checkout_counter_id={row.CounterId} AND bucket_utc={row.BucketUtc} AND camera_id={row.CameraId} AND source_type={row.SourceType})
                    """, ct);
            }
        }
        catch (System.Data.Common.DbException e) when (!ct.IsCancellationRequested)
        {
            services.GetService<ILogger<CheckoutWaitAccumulator>>()?.LogWarning(e, "Checkout wait history unavailable for completed interval; it needs Database V35");
        }
    }
}

/// <summary>
/// Finished waits of the last 15 minutes for the Operator, kept in memory only. Called under the coordinator's gate.
/// Each interval of a counter uses the camera that watched it longer, so two cameras on one counter never add up.
/// </summary>
internal sealed class CheckoutWaitWindow
{
    internal static readonly TimeSpan Length = TimeSpan.FromMinutes(15);
    private sealed class Part { public int Seconds; public readonly List<(DateTime At, double Seconds)> Waits = []; }
    private sealed class Source
    {
        public string Type = "";
        public Guid Session;
        public long LastSecond = -1;
        public readonly Dictionary<DateTime, Part> Parts = [];
    }
    private readonly Dictionary<(Guid Counter, Guid Camera), Source> sources = [];

    public void Observe(Guid cameraId, string type, AiMeasurementBatch batch, AiCheckoutObservation observed)
    {
        if (!CheckoutWaitAccumulator.Measured(observed)) return;
        if (!sources.TryGetValue((observed.CounterId, cameraId), out var source)) sources[(observed.CounterId, cameraId)] = source = new();
        // Replaying a video starts its average again instead of counting the same people twice.
        if (source.Type != type || type == TrafficSource.Recorded && source.Session != batch.SessionId) { source.Parts.Clear(); source.LastSecond = -1; }
        (source.Type, source.Session) = (type, batch.SessionId);
        foreach (var old in source.Parts.Keys.Where(at => at.AddSeconds(CheckoutWaitAccumulator.IntervalSeconds) <= batch.CapturedAt - Length).ToArray()) source.Parts.Remove(old);
        var interval = CheckoutWaitAccumulator.Interval(batch.CapturedAt);
        if (!source.Parts.TryGetValue(interval, out var part)) source.Parts[interval] = part = new();
        var second = batch.CapturedAt.Ticks / TimeSpan.TicksPerSecond;
        if (second > source.LastSecond) { part.Seconds++; source.LastSecond = second; }
        part.Waits.AddRange(observed.FinishedWaits!.Select(wait => (batch.CapturedAt, wait)));
    }

    /// <returns>Null when nothing was measured in the last 15 minutes.</returns>
    public (int Finished, double TotalSeconds)? Read(Guid counterId, DateTime now)
    {
        var since = now - Length;
        var parts = sources.Where(x => x.Key.Counter == counterId)
            .SelectMany(x => x.Value.Parts.Select(p => (x.Key.Camera, x.Value.Type, Start: p.Key, Part: p.Value)))
            .Where(p => p.Start.AddSeconds(CheckoutWaitAccumulator.IntervalSeconds) > since).ToArray();
        if (parts.Length == 0) return null;
        // Live and recorded data are never combined.
        var type = parts.Any(p => p.Type == TrafficSource.Live) ? TrafficSource.Live : TrafficSource.Recorded;
        var waits = parts.Where(p => p.Type == type).GroupBy(p => p.Start)
            .SelectMany(g => g.OrderByDescending(p => p.Part.Seconds).ThenBy(p => p.Camera).First().Part.Waits)
            .Where(w => w.At > since).ToArray();
        return (waits.Length, waits.Sum(w => w.Seconds));
    }

    public void Retain(IEnumerable<(Guid Counter, Guid Camera)> configured)
    {
        var keep = configured.ToHashSet();
        foreach (var key in sources.Keys.Where(key => !keep.Contains(key)).ToArray()) sources.Remove(key);
    }

    public void Clear() => sources.Clear();
}
