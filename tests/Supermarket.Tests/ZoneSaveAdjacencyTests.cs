using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class ZoneSaveAdjacencyTests
{
    private static readonly Point[] Rectangle = [new(.1m, .1m), new(.5m, .1m), new(.5m, .5m), new(.1m, .5m)];
    private static ZoneRequest Request(Guid[]? ids) => new("ZONE", "Updated zone", "STORE_AISLE", Rectangle) { AdjacentZoneIds = ids };

    [Fact]
    public async Task CreatesZoneWithBidirectionalLinks()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var floor = new Floor { FloorId = Guid.NewGuid() };
        var target = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId };
        store.Values.AddRange([floor, target]);
        var setup = new StoreSetup(store, new MonitoringSetupTests.User("ADMIN"));
        var saved = await setup.SaveZone(null, floor.FloorId, Request([target.ZoneId]), default);
        var links = store.Values.OfType<ZoneAdjacency>().ToArray();
        Assert.Equal(2, links.Length);
        Assert.Contains(links, x => x.ZoneId == saved.ZoneId && x.AdjacentZoneId == target.ZoneId);
        Assert.Contains(links, x => x.ZoneId == target.ZoneId && x.AdjacentZoneId == saved.ZoneId);
    }

    [Fact]
    public async Task OmittedLinksArePreservedAndEmptyArrayClearsBothDirections()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var floor = new Floor { FloorId = Guid.NewGuid() };
        var source = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId };
        var target = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId };
        store.Values.AddRange([floor, source, target,
            new ZoneAdjacency { ZoneAdjacencyId = Guid.NewGuid(), ZoneId = source.ZoneId, AdjacentZoneId = target.ZoneId },
            new ZoneAdjacency { ZoneAdjacencyId = Guid.NewGuid(), ZoneId = target.ZoneId, AdjacentZoneId = source.ZoneId }]);
        var setup = new StoreSetup(store, new MonitoringSetupTests.User("ADMIN"));
        await setup.SaveZone(source.ZoneId, null, Request(null), default);
        Assert.Equal(2, store.Values.OfType<ZoneAdjacency>().Count());
        await setup.SaveZone(source.ZoneId, null, Request([]), default);
        Assert.Empty(store.Values.OfType<ZoneAdjacency>());
    }

    [Fact]
    public async Task InvalidAdjacencyRejectsZoneEditsBeforeMutation()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var floor = new Floor { FloorId = Guid.NewGuid() };
        var source = new Zone { ZoneId = Guid.NewGuid(), FloorId = floor.FloorId, Name = "Original" };
        var target = new Zone { ZoneId = Guid.NewGuid(), FloorId = Guid.NewGuid() };
        store.Values.AddRange([floor, source, target]);
        var setup = new StoreSetup(store, new MonitoringSetupTests.User("ADMIN"));
        var error = await Assert.ThrowsAsync<AppError>(() => setup.SaveZone(source.ZoneId, null, Request([target.ZoneId]), default));
        Assert.Equal("ZONE_ADJACENCY_CROSS_FLOOR", error.Code);
        Assert.Equal("Original", source.Name);
        Assert.Empty(store.Values.OfType<ZoneAdjacency>());
    }
}
