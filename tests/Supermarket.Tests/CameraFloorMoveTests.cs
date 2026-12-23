using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class CameraFloorMoveTests
{
    private sealed class World
    {
        public readonly MonitoringSetupTests.MemoryStore Store = new();
        public readonly Floor From = new() { FloorId = Guid.NewGuid() };
        public readonly Floor To = new() { FloorId = Guid.NewGuid() };
        public readonly Camera Camera;
        public readonly CameraConnection Connection;
        public readonly CameraSetup Setup;
        public World()
        {
            Camera = new() { CameraId = Guid.NewGuid(), FloorId = From.FloorId, Code = "CAM-1", Name = "Camera", Status = "ACTIVE",
                InstalledAt = DateTime.UtcNow, WarrantyExpiresAt = DateTime.UtcNow.AddYears(1) };
            Connection = new() { ConnectionId = Guid.NewGuid(), CameraId = Camera.CameraId, StreamUri = "rtsp://camera.test/live", CredentialSecretRef = "stored-reference", IsEnabled = true };
            Store.Values.AddRange([From, To, Camera, Connection]);
            Setup = new(Store, new MonitoringSetupTests.User("ADMIN"), null!, null!, new StaffTaskTests.Clock());
        }
        public CameraRequest Request(bool clear = false) => new(Camera.Code, Camera.Name, null, null, null,
            Camera.InstalledAt!.Value, Camera.WarrantyExpiresAt!.Value, Camera.MapX, Camera.MapY, Camera.MapRotationDeg,
            "ACTIVE", To.FloorId, clear);
    }

    [Fact]
    public async Task MovesUnmappedCameraAndKeepsSource()
    {
        var w = new World();
        var result = await w.Setup.Save(w.Camera.CameraId, null, w.Request(), default);
        Assert.Equal(w.To.FloorId, result.FloorId);
        Assert.Equal("rtsp://camera.test/live", w.Connection.StreamUri);
        Assert.Equal("stored-reference", w.Connection.CredentialSecretRef);
        Assert.True(w.Connection.IsEnabled);
    }

    [Fact]
    public async Task RequiresConfirmationThenClearsPlacementAndBothKindsOfRoi()
    {
        var w = new World(); w.Camera.MapX = .2m; w.Camera.MapY = .4m; w.Camera.MapRotationDeg = 45;
        var mapping = new CameraZoneMapping { CameraZoneId = Guid.NewGuid(), CameraId = w.Camera.CameraId, ZoneId = Guid.NewGuid() };
        var checkout = new CameraCheckoutMapping { MappingId = Guid.NewGuid(), CameraId = w.Camera.CameraId, CheckoutCounterId = Guid.NewGuid() };
        w.Store.Values.AddRange([mapping, checkout]);
        var error = await Assert.ThrowsAsync<AppError>(() => w.Setup.Save(w.Camera.CameraId, null, w.Request(), default));
        Assert.Equal("CAMERA_FLOOR_CONFIRMATION_REQUIRED", error.Code);
        Assert.Equal(w.From.FloorId, w.Camera.FloorId);
        Assert.Contains(mapping, w.Store.Values);
        Assert.Contains(checkout, w.Store.Values);
        var result = await w.Setup.Save(w.Camera.CameraId, null, w.Request(true), default);
        Assert.Equal(w.To.FloorId, result.FloorId);
        Assert.Null(result.MapX); Assert.Null(result.MapY); Assert.Null(result.MapRotationDeg);
        Assert.DoesNotContain(mapping, w.Store.Values); Assert.DoesNotContain(checkout, w.Store.Values);
        Assert.True(w.Connection.IsEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoesNotRemoveActiveMonitoringSources(bool checkout)
    {
        var w = new World(); var zoneId = Guid.NewGuid();
        if (checkout)
        {
            var counter = new CheckoutCounter { CheckoutCounterId = Guid.NewGuid(), ZoneId = zoneId };
            w.Store.Values.AddRange([counter, new CameraCheckoutMapping { MappingId = Guid.NewGuid(), CameraId = w.Camera.CameraId, CheckoutCounterId = counter.CheckoutCounterId }]);
        }
        else w.Store.Values.Add(new CameraZoneMapping { CameraZoneId = Guid.NewGuid(), CameraId = w.Camera.CameraId, ZoneId = zoneId });
        w.Store.Values.Add(new MonitoringConfiguration { ConfigId = Guid.NewGuid(), ZoneId = zoneId, Status = "ACTIVE" });
        var error = await Assert.ThrowsAsync<AppError>(() => w.Setup.Save(w.Camera.CameraId, null, w.Request(true), default));
        Assert.Equal("MONITORING_ACTIVE", error.Code);
        Assert.Equal(w.From.FloorId, w.Camera.FloorId);
    }

    [Fact]
    public async Task MissingDestinationDoesNotChangeFloor()
    {
        var w = new World(); w.Store.Values.Remove(w.To);
        await Assert.ThrowsAsync<AppError>(() => w.Setup.Save(w.Camera.CameraId, null, w.Request(true), default));
        Assert.Equal(w.From.FloorId, w.Camera.FloorId);
    }

    [Fact]
    public async Task SameFloorDoesNotClearPlacement()
    {
        var w = new World(); w.Camera.MapX = .2m; w.Camera.MapY = .4m;
        await w.Setup.Save(w.Camera.CameraId, null, w.Request(true) with { FloorId = w.From.FloorId }, default);
        Assert.Equal(.2m, w.Camera.MapX); Assert.Equal(.4m, w.Camera.MapY);
    }
}
