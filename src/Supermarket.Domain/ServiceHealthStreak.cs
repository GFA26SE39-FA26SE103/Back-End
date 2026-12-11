namespace Supermarket.Domain;

public enum ServiceCondition { HEALTHY, DEGRADED, UNAVAILABLE, UNKNOWN }

/// <summary>Unknown breaks the run. Slow and unavailable observations both count as faults.</summary>
public sealed class ServiceHealthStreak
{
    private int failures;
    private int successes;

    public bool Qualifies(ServiceCondition status, int failuresToOpen, int successesToResolve)
    {
        bool fault = status is ServiceCondition.DEGRADED or ServiceCondition.UNAVAILABLE;
        failures = fault ? Math.Min(failures + 1, failuresToOpen) : 0;
        successes = status == ServiceCondition.HEALTHY ? Math.Min(successes + 1, successesToResolve) : 0;
        return failures >= failuresToOpen || successes >= successesToResolve;
    }
}
