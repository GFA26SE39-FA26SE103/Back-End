using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Infrastructure.Persistence;

public sealed class EfHistoricalRecommendationQueries(AppDbContext db) : IHistoricalRecommendationQueries
{
    public async Task<IReadOnlyList<TrafficSample>> Traffic(Guid zone, AnalyticsWindow window, CancellationToken ct)
    {
        if (!await db.Database.SqlQueryRaw<int>("SELECT COALESCE(COL_LENGTH('dbo.TrafficMetricBucket','source_type'),0) AS [Value]").AnyAsync(x => x != 0, ct))
            return [];
        return await db.Database.SqlQuery<TrafficSample>($"""
            SELECT b.zone_id AS ZoneId, z.name AS ZoneName, b.bucket_utc AS BucketUtc,
                   b.observed_seconds AS ObservedSeconds, b.people_seconds AS PeopleSeconds,
                   b.queue_seconds AS QueueSeconds, b.camera_id AS CameraId, b.configuration_key AS ConfigurationKey,
                   b.source_type AS SourceType, CAST(NULL AS int) AS MaxWaitSeconds
            FROM dbo.TrafficMetricBucket b
            JOIN dbo.Zone z ON z.zone_id=b.zone_id AND z.status='ACTIVE'
            JOIN dbo.Zone origin ON origin.zone_id={zone} AND origin.floor_id=z.floor_id
            WHERE b.source_type={TrafficSource.Live} AND b.bucket_utc >= {window.FromUtc} AND b.bucket_utc < {window.ToUtcExclusive}
              AND DATEADD(minute,5,b.bucket_utc) <= {window.GeneratedAt}
              AND (b.zone_id={zone} OR (z.zone_type='CHECKOUT' AND origin.zone_type='CHECKOUT'
                AND EXISTS (SELECT 1 FROM dbo.CheckoutCounter c WHERE c.zone_id=z.zone_id AND c.is_enabled=1)
                AND EXISTS (SELECT 1 FROM dbo.ZoneAdjacency a
                    WHERE (a.zone_id={zone} AND a.adjacent_zone_id=z.zone_id)
                       OR (a.adjacent_zone_id={zone} AND a.zone_id=z.zone_id))))
            """).ToListAsync(ct);
    }

    public IAsyncEnumerable<HistoricalRecordSample> ClearedEvents(Guid supermarketId, AnalyticsWindow window) =>
        Events(supermarketId, window).AsAsyncEnumerable();

    public IAsyncEnumerable<HistoricalRecordSample> RecordedIncidents(Guid supermarketId, AnalyticsWindow window) =>
        Incidents(supermarketId, window).AsAsyncEnumerable();

    public IAsyncEnumerable<HistoricalRecordSample> AllEvents(Guid supermarketId, AnalyticsWindow window) =>
        EventRecords(supermarketId, window, true).AsAsyncEnumerable();

    public IAsyncEnumerable<HistoricalRecordSample> AllIncidents(Guid supermarketId, AnalyticsWindow window) =>
        IncidentRecords(supermarketId, window, true).AsAsyncEnumerable();

    internal IQueryable<HistoricalRecordSample> Events(Guid supermarketId, AnalyticsWindow window) => EventRecords(supermarketId, window, false);

    internal IQueryable<HistoricalRecordSample> EventRecords(Guid supermarketId, AnalyticsWindow window, bool all) =>
        db.OperationalEvents.AsNoTracking()
            .Where(row => row.Zone.Floor.SupermarketId == supermarketId
                && row.Zone.Status == "ACTIVE"
                && (window.ZoneId == null || row.ZoneId == window.ZoneId)
                && row.DetectedAt >= window.FromUtc && row.DetectedAt < window.ToUtcExclusive
                && row.DetectedAt <= window.GeneratedAt
                && (all || row.Status == "CLEARED" && row.ClearedAt >= row.DetectedAt && row.ClearedAt <= window.GeneratedAt
                && HistoricalRecommendationReader.SupportedEventTypes.Contains(row.EventType.Code)))
            .Select(row => new HistoricalRecordSample(row.ZoneId, row.Zone.Name, row.EventType.Code, row.EventType.Name, row.DetectedAt,
                row.EventId, row.Status, row.Status == "CLEARED" && row.ClearedAt >= row.DetectedAt && row.ClearedAt <= window.GeneratedAt
                    && HistoricalRecommendationReader.SupportedEventTypes.Contains(row.EventType.Code), "UNKNOWN", row.MetadataJson, row.Priority, row.ClearedAt, null));

    internal IQueryable<HistoricalRecordSample> Incidents(Guid supermarketId, AnalyticsWindow window) => IncidentRecords(supermarketId, window, false);

    internal IQueryable<HistoricalRecordSample> IncidentRecords(Guid supermarketId, AnalyticsWindow window, bool all) =>
        db.Incidents.AsNoTracking()
            .Where(row => row.Zone.Floor.SupermarketId == supermarketId
                && row.Zone.Status == "ACTIVE"
                && (window.ZoneId == null || row.ZoneId == window.ZoneId)
                && row.CreatedAt >= window.FromUtc && row.CreatedAt < window.ToUtcExclusive && row.CreatedAt <= window.GeneratedAt
                && (all || row.Status != "DISMISSED"))
            .Select(row => new HistoricalRecordSample(row.ZoneId, row.Zone.Name, row.IncidentType.Code, row.IncidentType.Name, row.CreatedAt,
                row.IncidentId, row.Status, row.Status != "DISMISSED",
                row.SourceType == "STAFF_REPORT" ? "STAFF_REPORT" : row.SourceType == "MANUAL" ? "MANUAL" : "UNKNOWN",
                row.SourceType == "AI_DETECTION"
                    ? db.Set<IncidentDetection>().Where(d => d.IncidentId == row.IncidentId).Select(d => d.MetadataJson).FirstOrDefault() : null, null, null, row.SlaSnapshotJson, row.Title));
}
