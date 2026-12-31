using System.Data.Common;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Infrastructure.Persistence;

public sealed class EfAnalyticsQueries(AppDbContext db) : IAnalyticsQueries
{
    public IAsyncEnumerable<ActivityInstant> Activity(AnalyticsWindow w, bool details = false) => ActivityRows(w, details).AsAsyncEnumerable();

    internal IQueryable<ActivityInstant> ActivityRows(AnalyticsWindow w, bool details = false) =>
        db.OperationalEvents.AsNoTracking().Where(e => e.DetectedAt >= w.FromUtc && e.DetectedAt < w.ToUtcExclusive
            && e.DetectedAt <= w.GeneratedAt && (w.ZoneId == null || e.ZoneId == w.ZoneId))
        .Select(e => new { e.ZoneId, RecordedAt = e.DetectedAt, IsEvent = true, RecordId = e.EventId, TypeName = details ? e.EventType.Name : "" })
        .Concat(db.Incidents.AsNoTracking().Where(i => i.Status != "DISMISSED" && i.CreatedAt >= w.FromUtc && i.CreatedAt < w.ToUtcExclusive
            && i.CreatedAt <= w.GeneratedAt && (w.ZoneId == null || i.ZoneId == w.ZoneId))
        .Select(i => new { i.ZoneId, RecordedAt = i.CreatedAt, IsEvent = false, RecordId = i.IncidentId, TypeName = details ? i.IncidentType.Name : "" }))
        .Select(r => new ActivityInstant(r.ZoneId, r.RecordedAt, r.IsEvent, r.RecordId, r.TypeName));

    public async Task<List<AnalyticsBucket>> Read(AnalyticsWindow window, CancellationToken ct)
    {
        try
        {
            // Sequential queries: one scoped DbContext cannot execute concurrent commands.
            var rows = await Events(window).ToListAsync(ct);
            rows.AddRange(await Incidents(window).ToListAsync(ct));
            rows.AddRange(await Tasks(window).ToListAsync(ct));
            return rows;
        }
        catch (Exception error) when (error is DbException or TimeoutException)
        {
            throw new Supermarket.Application.ApplicationException("ANALYTICS_UNAVAILABLE", "Analytics data is temporarily unavailable. Retry later.", 503);
        }
    }

    public async Task<List<TrafficTotals>> Traffic(AnalyticsWindow window, string source, CancellationToken ct)
    {
        try
        {
            // Before V33 the table (or its longest wait) does not exist: nothing measured, not zero customers.
            if (!await db.Database.SqlQueryRaw<int>("SELECT COALESCE(COL_LENGTH('dbo.TrafficMetricBucket','max_wait_seconds'),0) AS [Value]").AnyAsync(x => x != 0, ct))
                return [];
            return await db.Database.SqlQuery<TrafficTotals>($"""
                SELECT b.zone_id AS ZoneId, b.hour_offset AS HourOffset, SUM(b.observed) AS ObservedSeconds, SUM(b.people_seconds) AS PeopleSeconds,
                       SUM(CASE WHEN b.queue_seconds IS NULL THEN 0 ELSE b.observed END) AS QueueObservedSeconds,
                       SUM(COALESCE(b.queue_seconds,0)) AS QueueSeconds, MAX(b.max_wait_seconds) AS MaxWaitSeconds
                FROM (SELECT t.zone_id, t.people_seconds, t.queue_seconds, t.max_wait_seconds, CAST(t.observed_seconds AS bigint) AS observed,
                             DATEDIFF(minute,{window.FromUtc},t.bucket_utc)/60 AS hour_offset,
                             ROW_NUMBER() OVER (PARTITION BY t.zone_id,t.bucket_utc ORDER BY t.observed_seconds DESC,t.camera_id) AS camera_rank
                      FROM dbo.TrafficMetricBucket t
                      WHERE t.source_type={source} AND t.bucket_utc >= {window.FromUtc} AND t.bucket_utc < {window.ToUtcExclusive}
                        AND t.bucket_utc <= {window.GeneratedAt} AND ({window.ZoneId} IS NULL OR t.zone_id={window.ZoneId})) b
                WHERE b.camera_rank=1
                GROUP BY b.zone_id, b.hour_offset
                """).ToListAsync(ct);
        }
        catch (Exception error) when (error is DbException or TimeoutException)
        {
            throw new Supermarket.Application.ApplicationException("ANALYTICS_UNAVAILABLE", "Analytics data is temporarily unavailable. Retry later.", 503);
        }
    }

    public async Task<List<WaitTotals>> Waits(AnalyticsWindow window, string source, CancellationToken ct)
    {
        try
        {
            // Before V35 the table does not exist: nothing measured, not zero waiting.
            if (!await db.Database.SqlQueryRaw<int>("SELECT COALESCE(OBJECT_ID('dbo.CheckoutMetricBucket','U'),0) AS [Value]").AnyAsync(x => x != 0, ct))
                return [];
            return await db.Database.SqlQuery<WaitTotals>($"""
                SELECT b.zone_id AS ZoneId, b.hour_offset AS HourOffset, SUM(CAST(b.finished_waits AS bigint)) AS FinishedWaits,
                       SUM(CAST(b.total_wait_seconds AS bigint)) AS TotalWaitSeconds, SUM(CAST(b.served_count AS bigint)) AS Served,
                       SUM(CAST(b.left_count AS bigint)) AS LeftQueue, SUM(CAST(b.lost_count AS bigint)) AS LostByCamera
                FROM (SELECT c.zone_id, t.finished_waits, t.total_wait_seconds, t.served_count, t.left_count, t.lost_count,
                             DATEDIFF(minute,{window.FromUtc},t.bucket_utc)/60 AS hour_offset,
                             ROW_NUMBER() OVER (PARTITION BY t.checkout_counter_id,t.bucket_utc ORDER BY t.observed_seconds DESC,t.camera_id) AS camera_rank
                      FROM dbo.CheckoutMetricBucket t
                      JOIN dbo.CheckoutCounter c ON c.checkout_counter_id=t.checkout_counter_id
                      WHERE t.source_type={source} AND t.bucket_utc >= {window.FromUtc} AND t.bucket_utc < {window.ToUtcExclusive}
                        AND t.bucket_utc <= {window.GeneratedAt} AND ({window.ZoneId} IS NULL OR c.zone_id={window.ZoneId})) b
                WHERE b.camera_rank=1
                GROUP BY b.zone_id, b.hour_offset
                """).ToListAsync(ct);
        }
        catch (Exception error) when (error is DbException or TimeoutException)
        {
            throw new Supermarket.Application.ApplicationException("ANALYTICS_UNAVAILABLE", "Analytics data is temporarily unavailable. Retry later.", 503);
        }
    }

    public async Task<List<StaffTaskTotals>> Staff(AnalyticsWindow w, CancellationToken ct)
    {
        try
        {
            var tasks = db.Tasks.AsNoTracking().Where(row => row.CreatedAt >= w.FromUtc && row.CreatedAt < w.ToUtcExclusive
                && row.CreatedAt <= w.GeneratedAt && (w.ZoneId == null || row.ZoneId == w.ZoneId));
            var completed = await tasks.Where(row => row.Status == "VERIFIED" && row.CurrentAssigneeUserId != null)
                .Select(row => new { StaffUserId = row.CurrentAssigneeUserId!.Value,
                    // Same eligibility as the resolution SLA of the whole team.
                    Evaluated = row.ResolutionDeadlineAt >= row.CreatedAt && row.VerifiedAt >= row.CreatedAt && row.VerifiedAt <= w.GeneratedAt,
                    Met = row.VerifiedAt <= row.ResolutionDeadlineAt })
                .GroupBy(row => row.StaffUserId)
                .Select(group => new { group.Key, Count = group.Count(), Evaluated = group.Count(row => row.Evaluated), Met = group.Count(row => row.Evaluated && row.Met) })
                .ToDictionaryAsync(row => row.Key, ct);
            // Each person's clock starts when they are asked, so earlier unanswered offers are not theirs.
            var responses = await db.TaskAssignmentHistories.AsNoTracking()
                .Where(row => row.Status == "ACCEPTED" && row.RespondedAt >= row.AssignedAt && row.RespondedAt <= w.GeneratedAt
                    && (row.AssignedByUserId == null || row.AssignedByUserId != row.StaffUserId)
                    && tasks.Any(task => task.TaskId == row.TaskId && task.Status != "CANCELLED"))
                .GroupBy(row => row.StaffUserId)
                .Select(group => new { group.Key, Count = group.Count(), Seconds = group.Sum(row => (double)(EF.Functions.DateDiffSecond(row.AssignedAt, row.RespondedAt) ?? 0)) })
                .ToDictionaryAsync(row => row.Key, ct);
            var ids = completed.Keys.Union(responses.Keys).ToArray();
            var people = await db.UserAccounts.AsNoTracking().Where(user => ids.Contains(user.UserId))
                .Select(user => new { user.UserId, user.FullName, Specialty = user.Specialty == null ? null : user.Specialty.Name }).ToListAsync(ct);
            return people.Select(user =>
            {
                var done = completed.GetValueOrDefault(user.UserId);
                var response = responses.GetValueOrDefault(user.UserId);
                return new StaffTaskTotals(user.UserId, user.FullName, user.Specialty, done?.Count ?? 0, done?.Evaluated ?? 0, done?.Met ?? 0,
                    response?.Count ?? 0, response?.Seconds ?? 0);
            }).ToList();
        }
        catch (Exception error) when (error is DbException or TimeoutException)
        {
            throw new Supermarket.Application.ApplicationException("ANALYTICS_UNAVAILABLE", "Analytics data is temporarily unavailable. Retry later.", 503);
        }
    }

    // Group by local calendar day using explicit UTC boundaries. This also supports DST
    // without assuming every local day lasts 24 hours or relying on SQL time-zone IDs.
    private sealed class Dated<T>
    {
        public T Row { get; set; } = default!;
        public int Day { get; set; }
    }
    private static IQueryable<Dated<T>> Days<T>(IQueryable<T> source, Expression<Func<T, DateTime>> timestamp, AnalyticsWindow window)
    {
        // Balance the CASE tree: SQL Server allows at most ten nested CASE levels.
        Expression Day(int first, int last)
        {
            if (first == last) return Expression.Constant(first);
            var middle = (first + last + 1) / 2;
            return Expression.Condition(Expression.GreaterThanOrEqual(timestamp.Body, Expression.Constant(window.DayStartsUtc[middle])),
                Day(middle, last), Day(first, middle - 1));
        }
        var projection = Expression.MemberInit(Expression.New(typeof(Dated<T>)),
            Expression.Bind(typeof(Dated<T>).GetProperty(nameof(Dated<T>.Row))!, timestamp.Parameters[0]),
            Expression.Bind(typeof(Dated<T>).GetProperty(nameof(Dated<T>.Day))!, Day(0, window.DayStartsUtc.Length - 1)));
        return source.Select(Expression.Lambda<Func<T, Dated<T>>>(projection, timestamp.Parameters));
    }

    internal IQueryable<AnalyticsBucket> Events(AnalyticsWindow w)
        => Days(db.OperationalEvents.AsNoTracking().Where(row => row.DetectedAt >= w.FromUtc && row.DetectedAt < w.ToUtcExclusive
                && row.DetectedAt <= w.GeneratedAt && (w.ZoneId == null || row.ZoneId == w.ZoneId)), row => row.DetectedAt, w)
            .GroupBy(item => new { item.Day, item.Row.ZoneId, item.Row.Status, item.Row.Priority })
            .Select(group => new AnalyticsBucket("EVENT", group.Key.Day, group.Key.ZoneId, group.Key.Status, group.Key.Priority, group.Count(), 0, 0,
                group.Count(item => item.Row.Status == "CLEARED" && item.Row.ClearedAt >= item.Row.DetectedAt && item.Row.ClearedAt <= w.GeneratedAt),
                group.Sum(item => item.Row.Status == "CLEARED" && item.Row.ClearedAt >= item.Row.DetectedAt && item.Row.ClearedAt <= w.GeneratedAt
                    ? (double)(EF.Functions.DateDiffSecond(item.Row.DetectedAt, item.Row.ClearedAt) ?? 0) : 0), "EXCLUDED", "EXCLUDED"));

    internal IQueryable<AnalyticsBucket> Incidents(AnalyticsWindow w)
        => Days(db.Incidents.AsNoTracking().Where(row => row.CreatedAt >= w.FromUtc && row.CreatedAt < w.ToUtcExclusive
                && row.CreatedAt <= w.GeneratedAt && (w.ZoneId == null || row.ZoneId == w.ZoneId)), row => row.CreatedAt, w)
            .GroupBy(item => new { item.Day, item.Row.ZoneId, item.Row.Status })
            .Select(group => new AnalyticsBucket("INCIDENT", group.Key.Day, group.Key.ZoneId, group.Key.Status, null, group.Count(), 0, 0,
                group.Count(item => item.Row.Status == "CLOSED" && item.Row.ClosedAt >= item.Row.CreatedAt && item.Row.ClosedAt <= w.GeneratedAt),
                group.Sum(item => item.Row.Status == "CLOSED" && item.Row.ClosedAt >= item.Row.CreatedAt && item.Row.ClosedAt <= w.GeneratedAt
                    ? (double)(EF.Functions.DateDiffSecond(item.Row.CreatedAt, item.Row.ClosedAt) ?? 0) : 0), "EXCLUDED", "EXCLUDED"));

    internal IQueryable<AnalyticsBucket> Tasks(AnalyticsWindow w)
        => Days(db.Tasks.AsNoTracking().Where(row => row.CreatedAt >= w.FromUtc && row.CreatedAt < w.ToUtcExclusive
                && row.CreatedAt <= w.GeneratedAt && (w.ZoneId == null || row.ZoneId == w.ZoneId)), row => row.CreatedAt, w)
            .GroupBy(item => new
            {
                item.Day, item.Row.ZoneId, item.Row.Status,
                ResponseSla = item.Row.Status == "CANCELLED" ? "EXCLUDED"
                    : item.Row.ResponseDeadlineAt == null || item.Row.ResponseDeadlineAt < item.Row.CreatedAt
                        || (item.Row.AcceptedAt == null && item.Row.Status != "OFFERED")
                        || item.Row.AcceptedAt < item.Row.CreatedAt || item.Row.AcceptedAt > w.GeneratedAt ? "UNAVAILABLE"
                    : item.Row.AcceptedAt != null ? (item.Row.AcceptedAt <= item.Row.ResponseDeadlineAt ? "MET" : "BREACHED")
                    : item.Row.ResponseDeadlineAt < w.GeneratedAt ? "BREACHED" : "PENDING",
                ResolutionSla = item.Row.Status == "CANCELLED" ? "EXCLUDED"
                    : item.Row.ResolutionDeadlineAt == null || item.Row.ResolutionDeadlineAt < item.Row.CreatedAt ? "UNAVAILABLE"
                    : item.Row.Status == "VERIFIED" ? (item.Row.VerifiedAt == null || item.Row.VerifiedAt < item.Row.CreatedAt || item.Row.VerifiedAt > w.GeneratedAt ? "UNAVAILABLE"
                        : item.Row.VerifiedAt <= item.Row.ResolutionDeadlineAt ? "MET" : "BREACHED")
                    : item.Row.ResolutionDeadlineAt < w.GeneratedAt ? "BREACHED" : "PENDING"
            })
            .Select(group => new AnalyticsBucket("TASK", group.Key.Day, group.Key.ZoneId, group.Key.Status, null, group.Count(),
                group.Count(item => item.Row.Status != "CANCELLED" && item.Row.AcceptedAt >= item.Row.CreatedAt && item.Row.AcceptedAt <= w.GeneratedAt),
                group.Sum(item => item.Row.Status != "CANCELLED" && item.Row.AcceptedAt >= item.Row.CreatedAt && item.Row.AcceptedAt <= w.GeneratedAt
                    ? (double)(EF.Functions.DateDiffSecond(item.Row.CreatedAt, item.Row.AcceptedAt) ?? 0) : 0),
                group.Count(item => item.Row.Status == "VERIFIED" && item.Row.VerifiedAt >= item.Row.CreatedAt && item.Row.VerifiedAt <= w.GeneratedAt),
                group.Sum(item => item.Row.Status == "VERIFIED" && item.Row.VerifiedAt >= item.Row.CreatedAt && item.Row.VerifiedAt <= w.GeneratedAt
                    ? (double)(EF.Functions.DateDiffSecond(item.Row.CreatedAt, item.Row.VerifiedAt) ?? 0) : 0), group.Key.ResponseSla, group.Key.ResolutionSla));
}
