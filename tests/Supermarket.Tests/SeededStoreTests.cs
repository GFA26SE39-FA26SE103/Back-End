using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using Store = Supermarket.Domain.Supermarket;

namespace Supermarket.Tests;

public sealed class SeededStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreCreationIsUnavailableWithOrWithoutASeed(bool hasSeed)
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var seeded = new Store { SupermarketId = Guid.NewGuid(), Code = "SEED", Name = "Seeded Store", Status = "ACTIVE" };
        if (hasSeed) store.Values.Add(seeded);
        await using var factory = new SetupOverviewTests.Factory(store);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");

        var response = await client.PostAsJsonAsync("/api/supermarkets", new StoreRequest("NEW", "New Store", null));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(hasSeed ? 1 : 0, store.Values.OfType<Store>().Count());
        if (hasSeed) Assert.Same(seeded, Assert.Single(store.Values.OfType<Store>()));
    }

    [Fact]
    public async Task SeededStoreSupportsReadsUpdatesAndFloorZoneCreation()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        var seeded = new Store { SupermarketId = Guid.NewGuid(), Code = "SEED", Name = "Seeded Store", Status = "ACTIVE" };
        store.Values.Add(seeded);
        await using var factory = new SetupOverviewTests.Factory(store);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");

        Assert.Equal(seeded.SupermarketId, Assert.Single((await client.GetFromJsonAsync<Store[]>("/api/supermarkets"))!).SupermarketId);
        Assert.Equal(seeded.SupermarketId, (await client.GetFromJsonAsync<Store>($"/api/supermarkets/{seeded.SupermarketId}"))!.SupermarketId);

        var update = await client.PatchAsJsonAsync($"/api/supermarkets/{seeded.SupermarketId}", new StoreRequest("SEED", "Updated Store", "Updated address"));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal("Updated Store", (await update.Content.ReadFromJsonAsync<Store>())!.Name);
        Assert.Equal(seeded.SupermarketId, Assert.Single(store.Values.OfType<Store>()).SupermarketId);

        var floorResponse = await client.PostAsJsonAsync($"/api/supermarkets/{seeded.SupermarketId}/floors", new FloorRequest(1, "First Floor", null, null, null));
        Assert.Equal(HttpStatusCode.Created, floorResponse.StatusCode);
        var floor = (await floorResponse.Content.ReadFromJsonAsync<Floor>())!;
        Assert.Equal(seeded.SupermarketId, floor.SupermarketId);

        var zoneResponse = await client.PostAsJsonAsync($"/api/floors/{floor.FloorId}/zones",
            new ZoneRequest("ZONE", "Test Zone", "AISLES", [new(0, 0), new(1, 0), new(1, 1), new(0, 1)]));
        Assert.Equal(HttpStatusCode.Created, zoneResponse.StatusCode);
        var zone = (await zoneResponse.Content.ReadFromJsonAsync<ZoneView>())!;
        Assert.Equal(floor.FloorId, zone.FloorId);
        Assert.Equal(floor.FloorId, Assert.Single((await client.GetFromJsonAsync<Floor[]>($"/api/supermarkets/{seeded.SupermarketId}/floors"))!).FloorId);
        Assert.Equal(zone.ZoneId, Assert.Single((await client.GetFromJsonAsync<ZoneView[]>($"/api/floors/{floor.FloorId}/zones"))!).ZoneId);
    }

    [Fact]
    public async Task UpdatingAnUnknownStoreDoesNotCreateIt()
    {
        var store = new MonitoringSetupTests.MemoryStore();
        await using var factory = new SetupOverviewTests.Factory(store);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");

        var response = await client.PatchAsJsonAsync($"/api/supermarkets/{Guid.NewGuid()}", new StoreRequest("MISSING", "Missing Store", null));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(store.Values.OfType<Store>());
    }

    [Fact]
    public async Task OpenApiKeepsStoreReadsAndFloorZoneCreationWithoutStoreCreation()
    {
        await using var factory = new SetupOverviewTests.Factory(new MonitoringSetupTests.MemoryStore())
            .WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Swagger:Enabled"] = "true" })));
        using var client = factory.CreateClient();
        using var spec = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
        var paths = spec.RootElement.GetProperty("paths");

        var stores = paths.GetProperty("/api/supermarkets");
        Assert.True(stores.TryGetProperty("get", out _));
        Assert.False(stores.TryGetProperty("post", out _));
        Assert.True(paths.GetProperty("/api/supermarkets/{id}").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty("/api/supermarkets/{id}").TryGetProperty("patch", out _));
        Assert.True(paths.GetProperty("/api/supermarkets/{id}/floors").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty("/api/floors/{id}/zones").TryGetProperty("post", out _));
    }
}
