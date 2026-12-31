namespace Supermarket.Application;

/// <summary>Counts of one Staff member. Tasks accepted by their own reporter have no response sample.</summary>
public sealed record StaffTaskTotals(Guid StaffUserId, string Name, string? Specialty, int Completed, int Evaluated, int OnTime,
    int ResponseSamples, double ResponseSeconds);
public sealed record AnalyticsStaffMember(Guid StaffUserId, string Name, string? Specialty, int CompletedTasks,
    double? OnTimePercent, AnalyticsDuration ResponseTime);
/// <summary>Recorded Task work listed by name. It is not a score, a ranking or a judgement of a person.</summary>
public sealed record AnalyticsStaff(AnalyticsWindow Period, AnalyticsStaffMember[] Staff);

public sealed partial class ManagerAnalytics
{
    public async Task<AnalyticsStaff> Staff(AnalyticsQuery query, CancellationToken ct)
    {
        var window = await Window(query, ct);
        return new(window, await StaffMembers(window, ct));
    }

    private async Task<AnalyticsStaffMember[]> StaffMembers(AnalyticsWindow window, CancellationToken ct)
        => (await queries.Staff(window, ct)).OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.StaffUserId)
            .Select(row => new AnalyticsStaffMember(row.StaffUserId, row.Name, row.Specialty, row.Completed,
                row.Evaluated == 0 ? null : 100.0 * row.OnTime / row.Evaluated,
                new(row.ResponseSamples, row.ResponseSamples == 0 ? null : row.ResponseSeconds / row.ResponseSamples))).ToArray();
}
