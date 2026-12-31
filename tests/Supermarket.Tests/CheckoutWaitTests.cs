using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Monitoring;
using Xunit;

namespace Supermarket.Tests;

public sealed class CheckoutWaitTests
{
    private static readonly DateTime Start = new(2026, 11, 9, 9, 0, 0, DateTimeKind.Utc);
    private static readonly CheckoutMappingSnapshot Lane = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Checkout",
        Guid.NewGuid(), Start, Start, [], [], true, .5m, []);

    private static MonitoringCameraSnapshot Camera(string source) =>
        new(Lane.CameraId, new() { SourceType = source }, "a", []) { CheckoutMappings = [Lane] };
    private static AiCheckoutObservation Seen(double[]? waits, int? served = 0, int? left = 0, int? lost = 0, bool usable = true) =>
        new(Lane.MappingId, Lane.CounterId, Lane.ConfigId, Start, Start, true, 1, usable, null, 1, waits, served, left, lost);
    private static AiMeasurementBatch Batch(Guid session, long sequence, double seconds, AiCheckoutObservation seen) =>
        new(2, session, Guid.Empty, sequence, Start.AddSeconds(seconds), (long)(seconds * 1000), "a", [], [seen]);

    [Fact]
    public void IntervalAddsOutcomesOnceAndIgnoresRepeatedBatches()
    {
        var buffer = new CheckoutWaitAccumulator(); var session = Guid.NewGuid();
        var first = Batch(session, 1, 1, Seen([30, 60], served: 1));
        Assert.Empty(buffer.Observe(Camera("LIVE"), first, true));
        Assert.Empty(buffer.Observe(Camera("LIVE"), first, true));
        // Same second: the outcome still counts, the observed second does not.
        buffer.Observe(Camera("LIVE"), Batch(session, 2, 1.5, Seen([], left: 1, lost: 2)), true);
        buffer.Observe(Camera("LIVE"), Batch(session, 3, 2, Seen([15], usable: false)), true);
        var row = Assert.Single(buffer.Observe(Camera("LIVE"), Batch(session, 4, 300, Seen([])), true));
        Assert.Equal(new CheckoutWaitSample(Lane.CounterId, Start, Lane.CameraId, "LIVE", 1, 2, 90, 1, 1, 2), row);
        Assert.Empty(buffer.Flush());
    }

    [Fact]
    public void RecordedVideoKeepsItsLastPartAndAnOlderAiServiceSavesNothing()
    {
        var buffer = new CheckoutWaitAccumulator();
        buffer.Observe(Camera("RECORDED"), Batch(Guid.NewGuid(), 1, 1, Seen([20], served: 1)), true);
        Assert.Equal("RECORDED", Assert.Single(buffer.Flush()).SourceType);
        buffer.Observe(Camera("RECORDED"), Batch(Guid.NewGuid(), 1, 2, Seen(null, null, null, null)), true);
        Assert.Empty(buffer.Flush());
    }

    [Fact]
    public void TwoCamerasOnOneCounterUseTheOneThatWatchedLonger()
    {
        var window = new CheckoutWaitWindow(); Guid longer = Guid.NewGuid(), shorter = Guid.NewGuid(), session = Guid.NewGuid();
        window.Observe(longer, "LIVE", Batch(session, 1, 1, Seen([40])), Seen([40]));
        window.Observe(longer, "LIVE", Batch(session, 2, 2, Seen([])), Seen([]));
        window.Observe(shorter, "LIVE", Batch(session, 1, 1, Seen([100])), Seen([100]));
        Assert.Equal((1, 40d), window.Read(Lane.CounterId, Start.AddSeconds(3)));
        Assert.Null(window.Read(Guid.NewGuid(), Start.AddSeconds(3)));
        window.Retain([(Lane.CounterId, shorter)]);
        Assert.Equal((1, 100d), window.Read(Lane.CounterId, Start.AddSeconds(3)));
    }

    [Fact]
    public void LiveAndRecordedAreNeverCombinedAndOldWaitsExpire()
    {
        var window = new CheckoutWaitWindow(); var session = Guid.NewGuid();
        window.Observe(Guid.NewGuid(), "RECORDED", Batch(session, 1, 1, Seen([500])), Seen([500]));
        window.Observe(Guid.NewGuid(), "LIVE", Batch(session, 1, 2, Seen([50])), Seen([50]));
        Assert.Equal((1, 50d), window.Read(Lane.CounterId, Start.AddSeconds(3)));
        Assert.Null(window.Read(Lane.CounterId, Start.AddMinutes(21)));
    }

    [Fact]
    public void ReplayingAVideoStartsItsAverageAgain()
    {
        var window = new CheckoutWaitWindow(); var camera = Guid.NewGuid();
        window.Observe(camera, "RECORDED", Batch(Guid.NewGuid(), 1, 1, Seen([20])), Seen([20]));
        window.Observe(camera, "RECORDED", Batch(Guid.NewGuid(), 1, 5, Seen([30])), Seen([30]));
        Assert.Equal((1, 30d), window.Read(Lane.CounterId, Start.AddSeconds(6)));
    }
}
