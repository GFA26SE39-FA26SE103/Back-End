using Supermarket.Domain;

namespace Supermarket.Application;

public sealed class ServiceHealthOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 30;
    public int TimeoutSeconds { get; set; } = 5;
    public int SlowMilliseconds { get; set; } = 1500;
    public int FailuresToOpen { get; set; } = 2;
    public int SuccessesToResolve { get; set; } = 2;
    public int? ResolvedRetentionDays { get; set; }
}

public sealed record ServiceCheck(string Service, string Status, DateTimeOffset? CheckedAt, long? ResponseMs,
    string Severity, string Summary, string? Reference);
public sealed record ServiceIssue(Guid Id, string Service, string Status, DateTimeOffset DetectedAt,
    DateTimeOffset? ResolvedAt, string Summary);
public sealed record ServiceHealthView(ServiceCheck[] Services, IReadOnlyList<ServiceIssue> Issues, bool HistoryAvailable);

public interface IServiceProbe
{
    Task<ServiceCheck> Observe(string service, string reference, CancellationToken ct);
}

public interface IServiceHealthHistory
{
    Task Save(IReadOnlyList<ServiceCheck> qualified, CancellationToken ct);
    Task<IReadOnlyList<ServiceIssue>> Recent(CancellationToken ct);
}

public sealed class ServiceHealthState
{
    internal static readonly string[] Names = ["Backend", "AI", "Database", "Cache", "Notifications"];
    internal readonly SemaphoreSlim Gate = new(1, 1);
    internal readonly Dictionary<string, ServiceHealthStreak> Streaks = Names.ToDictionary(name => name, _ => new ServiceHealthStreak());
    internal readonly Dictionary<string, List<ServiceCheck>> Pending = Names.ToDictionary(name => name, _ => new List<ServiceCheck>());
    internal volatile ServiceCheck[] Latest = Names.Select(name =>
        new ServiceCheck(name, "UNKNOWN", null, null, "INFO", "No observation yet.", null)).ToArray();

    internal void Queue(ServiceCheck check)
    {
        // During a database outage keep both boundaries of each contiguous state for replay.
        var entries = Pending[check.Service];
        if (entries.Count >= 2 && entries[^1].Status == check.Status && entries[^2].Status == check.Status)
            entries[^1] = check;
        else
            entries.Add(check);
    }
}

public sealed class ServiceHealth(ServiceHealthState state, IServiceProbe probe, IServiceHealthHistory history,
    ServiceHealthOptions options, IClock clock, IHealthUpdates? realtime = null)
{
    public async Task<ServiceHealthView> Read(CancellationToken ct)
    {
        var maxAge = TimeSpan.FromSeconds(2 * options.IntervalSeconds + options.TimeoutSeconds);
        var checks = state.Latest.Select(x => x.CheckedAt.HasValue && clock.UtcNow - x.CheckedAt.Value.UtcDateTime > maxAge
            ? x with { Status = "UNKNOWN", Summary = "Last check is stale.", Severity = "INFO" } : x).ToArray();
        try { return new(checks, await history.Recent(ct), true); }
        catch (HealthHistoryUnavailableException) { return new(checks, [], false); }
    }

    public async Task Check(string reference, CancellationToken ct)
    {
        await state.Gate.WaitAsync(ct);
        var observed = false;
        try
        {
            var checks = await Task.WhenAll(ServiceHealthState.Names.Select(name => probe.Observe(name, reference, ct)));
            state.Latest = checks;
            observed = true;
            foreach (var check in checks)
            {
                if (state.Streaks[check.Service].Qualifies(Enum.Parse<ServiceCondition>(check.Status), options.FailuresToOpen, options.SuccessesToResolve))
                    state.Queue(check);
            }

            var pending = state.Pending.Values.SelectMany(entries => entries).ToArray();
            if (pending.Length == 0) return;
            try { await history.Save(pending, ct); }
            catch (HealthHistoryUnavailableException) { return; }
            foreach (var entries in state.Pending.Values) entries.Clear();
        }
        finally
        {
            state.Gate.Release();
            // Read() can expose new live checks even while issue-history persistence is unavailable.
            if (observed) realtime?.Changed();
        }
    }
}

public sealed class HealthHistoryUnavailableException() : Exception("Service health history is unavailable.");
