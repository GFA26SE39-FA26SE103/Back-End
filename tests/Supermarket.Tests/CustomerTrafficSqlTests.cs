using Microsoft.Extensions.DependencyInjection;
using Supermarket.Application;
using Supermarket.Infrastructure.Monitoring;
using Xunit;

namespace Supermarket.Tests;

public sealed partial class ApiFlowTests
{
    [Fact]
    public async Task CustomerTrafficKeepsSourcesApartAndAddsAReplayOfTheSameInterval()
    {
        using var admin = await Admin();
        var floor = await Floor(admin);
        var zone = (await Zone(admin, floor)).ZoneId;
        var camera = (await Camera(admin, floor)).CameraId;
        var overlapping = (await Camera(admin, floor)).CameraId;
        // 18:00 on a past store day (UTC+7).
        var day = DateTime.UtcNow.Date.AddDays(-3);
        var at = DateTime.SpecifyKind(day.AddHours(11), DateTimeKind.Utc);
        TrafficSample Row(string source, int seconds, long people, long? queue, Guid? by = null, int? wait = null) => new(zone, "", at, seconds, people, queue, by ?? camera, "k", source, wait);

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Task Save(params TrafficSample[] rows) => TrafficAccumulator.Save(services, rows, default);
        await Save(Row("LIVE", 300, 2400, 600, wait: 270));
        await Save(Row("LIVE", 300, 9000, 9000)); // A second live writer never overwrites or doubles the interval.
        await Save(Row("LIVE", 200, 200, 0, overlapping)); // Overlapping camera: the better covered one is used, never the sum.
        await Save(Row("RECORDED", 60, 120, null, wait: 90));
        await Save(Row("RECORDED", 60, 360, null)); // Replay inside the same interval.
        await Save(Row("RECORDED", 200, 9000, null)); // More seconds than the interval has: rejected.

        var calendar = services.GetRequiredService<StoreCalendar>();
        var date = DateOnly.FromDateTime(day);
        var window = new AnalyticsWindow(date, date, calendar.TimeZone.Id, calendar.DayStart(date), calendar.DayStart(date.AddDays(1)), DateTime.UtcNow, zone, [calendar.DayStart(date)]);
        var analytics = services.GetRequiredService<IAnalyticsQueries>();
        Assert.Equal(new TrafficTotals(zone, 18, 300, 2400, 300, 600, 270), Assert.Single(await analytics.Traffic(window, "LIVE", default)));
        Assert.Equal(new TrafficTotals(zone, 18, 120, 480, 0, 0, 90), Assert.Single(await analytics.Traffic(window with { ZoneId = null }, "RECORDED", default), row => row.ZoneId == zone));

        var evidence = await services.GetRequiredService<IHistoricalRecommendationQueries>().Traffic(zone, window, default);
        Assert.Equal(2, evidence.Count);
        Assert.All(evidence, row => Assert.Equal("LIVE", row.SourceType));
    }
}
