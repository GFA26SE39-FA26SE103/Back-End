using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;
using Task = System.Threading.Tasks.Task;

namespace Supermarket.Infrastructure.Monitoring;

public sealed class EfServiceHealthHistory(AppDbContext db, StoreCalendar calendar, IClock clock, ServiceHealthOptions options,
    ILogger<EfServiceHealthHistory> log) : IServiceHealthHistory
{
    public async Task Save(IReadOnlyList<ServiceCheck> qualified, CancellationToken ct)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // One writer at a time across API instances. The lock is SQL Server specific; tests use SQLite.
            if (db.Database.IsSqlServer())
                await db.Database.ExecuteSqlRawAsync("""
                DECLARE @result int;
                EXEC @result = sp_getapplock @Resource = 'FA26SE103_ServiceHealth', @LockMode = 'Exclusive',
                    @LockOwner = 'Transaction', @LockTimeout = 5000;
                IF @result < 0 THROW 51521, 'Service health writer busy.', 1;
                """, ct);
            foreach (var group in qualified.GroupBy(check => check.Service))
            {
                var latest = await db.ServiceHealthEvents.Where(e => e.ServiceName == group.Key)
                    .OrderByDescending(e => e.DetectedAt).ThenByDescending(e => e.HealthEventId).FirstOrDefaultAsync(ct);
                foreach (var check in group)
                {
                    var at = DateTimeOffset.FromUnixTimeMilliseconds(check.CheckedAt!.Value.ToUnixTimeMilliseconds()).UtcDateTime;
                    if (latest is not null && (at < latest.DetectedAt || at <= latest.ResolvedAt)) continue;
                    if (check.Status == "HEALTHY")
                    {
                        if (latest is { ResolvedAt: null }) latest.ResolvedAt = at;
                        continue;
                    }
                    if (latest is null || latest.ResolvedAt.HasValue)
                    {
                        latest = new ServiceHealthEvent { HealthEventId = Guid.NewGuid(), ServiceName = group.Key, DetectedAt = at };
                        db.ServiceHealthEvents.Add(latest);
                    }
                    latest.Status = check.Status;
                    latest.ErrorSummary = check.Summary;
                }
            }
            await db.SaveChangesAsync(ct);
            if (options.ResolvedRetentionDays is { } days)
            {
                var cutoff = clock.UtcNow.AddDays(-days);
                await db.ServiceHealthEvents.Where(e => e.ResolvedAt < cutoff).ExecuteDeleteAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or TimeoutException)
        {
            db.ChangeTracker.Clear();
            log.LogWarning("Service health history write unavailable ({ErrorType}), reference {Reference}",
                ex.GetType().Name, qualified.FirstOrDefault()?.Reference);
            throw new HealthHistoryUnavailableException();
        }
    }

    public async Task<IReadOnlyList<ServiceIssue>> Recent(CancellationToken ct)
    {
        try
        {
            var query = db.ServiceHealthEvents.AsNoTracking();
            var open = await query.Where(e => e.ResolvedAt == null).OrderByDescending(e => e.DetectedAt).ToListAsync(ct);
            var resolved = await query.Where(e => e.ResolvedAt != null).OrderByDescending(e => e.ResolvedAt).Take(50).ToListAsync(ct);
            return open.Concat(resolved).DistinctBy(e => e.HealthEventId).Select(e => new ServiceIssue(e.HealthEventId,
                e.ServiceName, e.Status, Local(e.DetectedAt), e.ResolvedAt.HasValue ? Local(e.ResolvedAt.Value) : null,
                SafeSummary(e.ErrorSummary))).ToArray();
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            log.LogWarning("Service health history read unavailable ({ErrorType})", ex.GetType().Name);
            throw new HealthHistoryUnavailableException();
        }
    }

    private DateTimeOffset Local(DateTime utc) => TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), calendar.TimeZone);

    // Historical rows may have been written by external tooling. Only show our safe diagnostics.
    private static string SafeSummary(string? value) => value switch
    {
        "The response exceeded the slow-check threshold." or "The health check timed out." or "The dependency check failed."
            or "Backend host is starting or stopping." or "AI responded without confirming readiness." or "Push provider could not initialize." => value,
        _ when value is { Length: 28 } && value.StartsWith("AI health returned HTTP ", StringComparison.Ordinal)
            && int.TryParse(value.AsSpan(24, 3), out var status) && status is >= 100 and <= 599 && value[^1] == '.' => value,
        _ => "See the service-check log for details."
    };
}
