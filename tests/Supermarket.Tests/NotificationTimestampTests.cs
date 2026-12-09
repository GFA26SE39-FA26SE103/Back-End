using System.Text.Json;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence;
using Xunit;

namespace Supermarket.Tests;

public sealed class NotificationTimestampTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SqlTimestampsSerializeAsUtcWithoutChangingClockValues(bool read)
    {
        var stored = new DateTime(2026, 12, 9, 11, 9, 0, DateTimeKind.Unspecified);
        var row = new NotificationView(Guid.NewGuid(), "CAMERA_HEALTH_OPENED", "Camera", "Blurred",
            "WARNING", null, null, stored, read ? stored.AddMinutes(1) : null);
        var result = EfNotificationInboxStore.Utc(row);
        Assert.Equal(stored.Ticks, result.CreatedAt.Ticks);
        Assert.Equal(DateTimeKind.Utc, result.CreatedAt.Kind);
        Assert.Equal(row.ReadAt?.Ticks, result.ReadAt?.Ticks);
        if (read) Assert.Equal(DateTimeKind.Utc, result.ReadAt!.Value.Kind);
        else Assert.Null(result.ReadAt);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.EndsWith("Z", json.RootElement.GetProperty("CreatedAt").GetString());
        if (read) Assert.EndsWith("Z", json.RootElement.GetProperty("ReadAt").GetString());
        var vietnam = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
        Assert.Equal(18, TimeZoneInfo.ConvertTimeFromUtc(result.CreatedAt, vietnam).Hour);
    }
}
