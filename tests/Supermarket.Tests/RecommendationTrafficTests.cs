using Supermarket.Application;
using Supermarket.Infrastructure.Monitoring;
using Xunit;

namespace Supermarket.Tests;

public sealed class RecommendationTrafficTests
{
    private static readonly DateTime Start = new(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void OnlyPairsReliableConcurrentObservations()
    {
        var origin = Guid.NewGuid();
        var other = Guid.NewGuid();
        var times = Enumerable.Range(0,5).Select(i => Start.AddDays(i)).ToArray();
        var rows = times.SelectMany(t => new[] {
            new TrafficSample(origin, "A", t, 300, 3000, 2400, origin, "a"),
            new TrafficSample(other, "B", t, 300, 900, 300, other, "b")
        }).ToList();
        rows.RemoveAt(9);
        var result = TrafficComparison.Compare(origin, times, rows)!;
        Assert.Equal(4, result.MatchedSamples);
        Assert.Equal(8, result.MatchedSourceQueue);
        Assert.Equal(1, result.AdjacentQueue);
        rows[1] = rows[1] with { ObservedSeconds = 239 };
        Assert.Null(TrafficComparison.Compare(origin, times, rows)!.AdjacentZone);
        rows.Add(rows[0] with { CameraId = Guid.NewGuid() });
        Assert.Equal(4, TrafficComparison.Compare(origin, times, rows)!.Samples);
    }

    [Fact]
    public void SamplingSkipsReplayDuplicatesAndMissingSeconds()
    {
        var zone = new MonitoringZoneSnapshot(Guid.NewGuid(), "A", Guid.NewGuid(), Start, [], .5m, []);
        var snapshot = new MonitoringCameraSnapshot(Guid.NewGuid(), new() { SourceType = "LIVE" }, "a", [zone]);
        var buffer = new TrafficAccumulator();
        TrafficSample[] Observe(int sec) => buffer.Observe(snapshot, new(1, Guid.Empty, Guid.Empty, sec,
            Start.AddSeconds(sec), sec * 1000, "a", [new(zone.ZoneId, zone.ConfigId, Start, 5, 0)]));
        Observe(1);
        Observe(1);
        Observe(60);
        snapshot.Connection.SourceType = "RECORDED";
        Observe(61);
        snapshot.Connection.SourceType = "LIVE";
        var bucket = Assert.Single(Observe(300));
        Assert.Equal(2, bucket.ObservedSeconds);
        Assert.Equal(10, bucket.PeopleSeconds);
        Assert.Null(bucket.QueueSeconds);
    }
}
