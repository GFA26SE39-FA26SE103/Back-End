using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Infrastructure.Persistence;

public sealed class EfHistoricalRecommendationQueries(AppDbContext db) : IHistoricalRecommendationQueries
{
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
                    ? db.Set<IncidentDetection>().Where(d => d.IncidentId == row.IncidentId).Select(d => d.MetadataJson).FirstOrDefault() : null, null, null, row.SlaSnapshotJson));
}
