using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class ObstructionObjectCatalogTests
{
    private readonly MonitoringSetupTests.MemoryStore store = new();
    private ObstructionObjectCatalog Catalog(string role = "ADMIN") => new(store, new MonitoringSetupTests.User(role), new Clock());

    [Fact]
    public async Task CreateNormalizesPromptAndRecordsAudit()
    {
        var created = await Catalog().Create(new(" Shopping cart ", " Shopping   CART "), default);
        Assert.Equal(("Shopping cart", "shopping cart", "ACTIVE"), (created.Name, created.Prompt, created.Status));
        Assert.Equal(created, Assert.Single(await Catalog().List(default)));
        var renamed = await Catalog().Update(created.ObstructionObjectId, new("Cart", "shopping cart", "INACTIVE"), default);
        Assert.Equal(("Cart", "INACTIVE"), (renamed.Name, renamed.Status));
        Assert.Equal(["CREATE_OBSTRUCTION_OBJECT", "UPDATE_OBSTRUCTION_OBJECT"], store.Values.OfType<AuditLog>().Select(a => a.Action));
    }

    [Fact]
    public async Task DuplicatePromptIsRejectedIgnoringCaseAndSpacing()
    {
        await Catalog().Create(new("Box", "cardboard box"), default);
        Assert.Equal("OBSTRUCTION_OBJECT_DUPLICATE", (await Assert.ThrowsAsync<AppError>(() =>
            Catalog().Create(new("Carton", "Cardboard  Box"), default))).Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("12345678901234567890123456789012345678901")]
    public async Task PromptOutsideTheAiLimitIsRejected(string prompt)
    {
        await Assert.ThrowsAsync<DomainException>(() => Catalog().Create(new("Object", prompt), default));
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task ActiveObjectsAreCappedAtTheAiLimitButInactiveOnesAreNot()
    {
        for (var i = 0; i < ObstructionObjectPolicy.MaxActive; i++) await Catalog().Create(new($"Object {i}", $"object {i}"), default);
        Assert.Equal("OBSTRUCTION_OBJECT_LIMIT", (await Assert.ThrowsAsync<AppError>(() =>
            Catalog().Create(new("Extra", "extra"), default))).Code);
        var spare = await Catalog().Create(new("Spare", "spare", "INACTIVE"), default);
        Assert.Equal("OBSTRUCTION_OBJECT_LIMIT", (await Assert.ThrowsAsync<AppError>(() =>
            Catalog().Update(spare.ObstructionObjectId, new("Spare", "spare"), default))).Code);
    }

    [Fact]
    public async Task OnlyAdminCanReadOrChangeTheList()
    {
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => Catalog("OPERATOR").List(default))).Code);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => Catalog("MANAGER").Create(new("Box", "box"), default))).Code);
    }

    private sealed class Clock : IClock { public DateTime UtcNow => DateTime.UnixEpoch; }
}
