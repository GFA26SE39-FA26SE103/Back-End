using Supermarket.Application;
using Xunit;

namespace Supermarket.Tests;

public sealed class StaffingImpactTests
{
    private static readonly DateTime Start = new(2026, 12, 14, 11, 0, 0, DateTimeKind.Utc);
    private static readonly StaffingImpact Trial = new(new(2026, 12, 21), "Floor Staff", 1, "INSUFFICIENT");
    private static TrafficSample[] Hour(DateTime start, int queue, int people = 10) =>
        Enumerable.Range(0, 12).Select(i => new TrafficSample(Guid.Empty, "Checkout 1", start.AddMinutes(5 * i),
            300, people * 300, queue * 300, Guid.Empty, "same")).ToArray();

    private static StaffingImpact Compare(TrafficSample[] after) =>
        ImpactComparison.Compare(Trial, Start, Start.AddDays(7), Hour(Start, 8), after, true);

    [Theory]
    [InlineData(3, "IMPROVED")]
    [InlineData(0, "IMPROVED")]
    [InlineData(7, "STABLE")]
    [InlineData(10, "WORSENED")]
    public void IncludesQuietPeriods(int queue, string status)
    {
        var result = Compare(Hour(Start.AddDays(7), queue));
        Assert.Equal(status, result.Status);
        Assert.Equal(8d, result.Before);
        Assert.Equal((double)queue, result.After);
    }

    [Fact]
    public void RejectsUnreliableIntervals()
    {
        var next = Start.AddDays(7);
        var samples = Hour(next, 2);
        Assert.Equal("INSUFFICIENT", Compare(Hour(next, 2, 5)).Status);
        Assert.Equal("INSUFFICIENT", Compare(samples[1..]).Status);
        foreach (var invalid in new[] { samples[1], samples[0] with { ConfigurationKey = "changed" },
            samples[0] with { ObservedSeconds = 239 }, samples[0] with { QueueSeconds = null } })
        {
            samples[0] = invalid;
            Assert.Equal("INSUFFICIENT", Compare(samples).Status);
        }
    }
}
