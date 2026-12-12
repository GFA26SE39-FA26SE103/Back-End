using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Supermarket.Infrastructure.Persistence;
using AppDbContext = Supermarket.Infrastructure.Persistence.Scaffolded.AppDbContext;
using System.Net;
using Microsoft.Extensions.Caching.Memory;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Supermarket.Api.Controllers;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Ai;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class RecommendationSettingsTests
{
    private readonly MonitoringSetupTests.MemoryStore store = new();
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly IOptions<RecommendationAiOptions> defaults = Options.Create(new RecommendationAiOptions
        { Model = "gpt-5-mini", ApiKey = "default-test-key" });
    private readonly Provider provider = new();
    private RecommendationSettings Settings(string role = "ADMIN") =>
        new(store, new Current(Guid.NewGuid(), role), new Clock(DateTime.UtcNow), defaults, keys);

    private OpenAiRecommendationModel Client(RecommendationSettings settings) =>
        new(new HttpClient(provider) { BaseAddress = new Uri("https://unit-test.invalid/v1/") }, defaults,
            NullLogger<OpenAiRecommendationModel>.Instance, settings);

    private static RecommendationSettingsRequest Change(RecommendationSettingsView view, string? key = null) =>
        new() { Revision = view.Revision, Model = "gpt-5-nano", ReasoningEffort = "low", ApiKey = key };

    [Fact]
    public async Task ProbeDoesNotWriteAndSaveProtectsKeyAndAppliesItUntilReset()
    {
        var settings = Settings();
        var client = Client(settings);
        var before = await settings.Get(default);
        Assert.Equal("default", before.KeySource);
        Assert.Equal("gpt-5-mini", before.DefaultModel);
        const string key = "custom-test-secret-1234";
        var request = Change(before, key);
        await settings.Validate(request, client, false, default);
        Assert.Empty(store.Values);
        var saved = await settings.Validate(request, client, true, default);
        Assert.Equal("custom", saved.KeySource);
        Assert.DoesNotContain("1234", JsonSerializer.Serialize(saved with { Revision = "" }));
        var rows = store.Values.OfType<SystemSetting>().ToList();
        Assert.Equal(3, rows.Count);
        var encrypted = rows.Single(s => s.SettingKey == "Recommendation.ApiKey").SettingValue;
        Assert.NotEqual(key, encrypted);
        var audit = Assert.Single(store.Values.OfType<AuditLog>());
        Assert.Equal("UPDATE_RECOMMENDATION_SETTINGS", audit.Action);
        Assert.DoesNotContain(key, JsonSerializer.Serialize(saved) + JsonSerializer.Serialize(store.Values));
        Assert.DoesNotContain("1234", audit.NewValuesJson);
        Assert.DoesNotContain(encrypted, audit.NewValuesJson);
        await Choose(client);
        Assert.Equal((key, "gpt-5-nano", "low"), provider.Last);
        Assert.Equal("SETTINGS_CHANGED", (await Assert.ThrowsAsync<AppError>(() =>
            settings.Validate(request, client, true, default))).Code);
        var kept = await settings.Validate(Change(saved), client, true, default);
        Assert.Equal(key, provider.Last.Key);
        await settings.Validate(new() { Revision = kept.Revision, Model = null, ReasoningEffort = null, UseDefaultKey = true },
            client, true, default);
        Assert.Empty(store.Values.OfType<SystemSetting>());
        await Choose(client);
        Assert.Equal(("default-test-key", "gpt-5-mini", (string?)null), provider.Last);
    }

    [Fact]
    public async Task RejectsUnsupportedSettingsAndFailedProviderWithoutSaving()
    {
        var settings = Settings();
        var client = Client(settings);
        var before = await settings.Get(default);
        foreach (var model in new[] { "unknown", "gpt-4.1-mini" })
            await Assert.ThrowsAsync<AppError>(() => settings.Validate(new()
                { Revision = before.Revision, Model = model, ReasoningEffort = "high" }, client, true, default));
        Assert.Null(provider.Last.Key);
        provider.Fail = true;
        var error = await Assert.ThrowsAsync<AppError>(() => settings.Validate(Change(before), client, true, default));
        Assert.Equal("AI_CONNECTION_FAILED", error.Code);
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task AdminOnly()
    {
        Assert.Equal("ADMIN", Assert.Single(typeof(RecommendationSettingsController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>()).Roles);
        var manager = Settings("MANAGER");
        var request = Change(await Settings().Get(default));
        await Assert.ThrowsAsync<AppError>(() => manager.Get(default));
        foreach (var save in new[] { false, true })
            await Assert.ThrowsAsync<AppError>(() => manager.Validate(request, Client(manager), save, default));
        Assert.Null(provider.Last.Key);
    }

    [Fact]
    public async Task SqlitePersistsOverridesAndRollsBackWhenAuditCannotBeWritten()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE SystemSetting (setting_id TEXT PRIMARY KEY, setting_key TEXT UNIQUE, setting_value TEXT,
                value_type TEXT, updated_by_user_id TEXT, updated_at TEXT);
            CREATE TABLE AuditLog (audit_log_id TEXT PRIMARY KEY, user_id TEXT, action TEXT NOT NULL,
                entity_type TEXT NOT NULL, entity_id TEXT, old_values_json TEXT, new_values_json TEXT,
                reason TEXT, ip_address TEXT, created_at TEXT NOT NULL, result_status TEXT);
            """;
        await cmd.ExecuteNonQueryAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var clock = new Clock(DateTime.UtcNow);
        var ef = new EfSetupStore(db, clock);
        var user = new Current(Guid.NewGuid(), "ADMIN");
        var service = new RecommendationSettings(ef, user, clock, defaults, keys);
        var first = await service.Validate(Change(await service.Get(default), "saved-secret"), Client(service), true, default);
        Assert.Equal(3, await db.SystemSettings.CountAsync());
        Assert.Equal(user.UserId, (await db.AuditLogs.SingleAsync()).UserId);
        var lostKeys = new RecommendationSettings(ef, user, clock, defaults, new EphemeralDataProtectionProvider());
        Assert.Equal("unreadable", (await lostKeys.Get(default)).KeySource);
        await Assert.ThrowsAsync<AppError>(() => Choose(Client(lostKeys)));
        cmd.CommandText = "DROP TABLE AuditLog";
        await cmd.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<DbUpdateException>(() => service.Validate(Change(first, "replacement-key"), Client(service), true, default));
        await Choose(Client(service));
        Assert.Equal("saved-secret", provider.Last.Key);
        Assert.Equal(first.Revision, (await service.Get(default)).Revision);
    }

    [Fact]
    public async Task CatalogOnlyIncludesTextCandidatesAndCachesPerCredential()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var http = new HttpClient(provider) { BaseAddress = new Uri("https://unit-test.invalid/v1/") };
        var catalog = new RecommendationModelCatalog(http, cache, Settings());
        var models = await catalog.List(new(), default);
        Assert.Equal(new[] { "gpt-4o", "gpt-5.1", "o3-mini" }, models);
        Assert.Equal(models, await catalog.List(new(), default));
        await catalog.List(new() { ApiKey = "new-test-key" }, default);
        Assert.Equal(new[] { "default-test-key", "new-test-key" }, provider.Keys);
        var manager = new RecommendationModelCatalog(http, cache, Settings("MANAGER"));
        await Assert.ThrowsAsync<AppError>(() => manager.List(new(), default));
        Assert.Empty(store.Values);
        provider.Fail = true;
        var error = await Assert.ThrowsAsync<AppError>(() => catalog.List(new() { ApiKey = "bad-test-key" }, default));
        Assert.Equal("AI_KEY_INVALID", error.Code);
        Assert.DoesNotContain("bad-test-key", error.Message);
        provider.Fail = false;
        await catalog.List(new() { ApiKey = "bad-test-key" }, default);
        Assert.Equal(4, provider.Keys.Count);
    }

    private static Task<RecommendationChoice> Choose(OpenAiRecommendationModel client) =>
        client.Choose(new("LONG_QUEUE", "WARNING", 7, "PEOPLE", 5, 10, 30, "HIGH"), ["NONE"], default);

    private sealed record Current(Guid UserId, string Role) : ICurrentUser;
    private sealed record Clock(DateTime UtcNow) : IClock;
    private sealed class Provider : HttpMessageHandler
    {
        public (string? Key, string? Model, string? Effort) Last;
        public bool Fail;
        public List<string> Keys { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/v1/models", request.RequestUri!.PathAndQuery);
                Keys.Add(request.Headers.Authorization!.Parameter!);
                if (Fail) return new(HttpStatusCode.Unauthorized);
                string[] ids = ["gpt-4o", "gpt-4o", "gpt-5.1", "o3-mini", "gpt-4o-audio-preview", "gpt-4o-realtime-preview",
                    "gpt-4o-mini-tts", "gpt-4o-transcribe", "gpt-image-1", "gpt-5-codex", "text-embedding-3-small", "whisper-1"];
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = ids.Select(id => new { id }) }) };
            }
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            Last = (request.Headers.Authorization?.Parameter, root.GetProperty("model").GetString(),
                root.TryGetProperty("reasoning", out var r) ? r.GetProperty("effort").GetString() : null);
            if (Fail) return new(HttpStatusCode.Unauthorized);
            var text = root.GetProperty("text").GetProperty("format").GetProperty("name").GetString() == "connection_test"
                ? """{"ok":true}""" : """{"action":"NONE","confidence":"HIGH"}""";
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { status = "completed",
                output = new[] { new { type = "message", content = new[] { new { type = "output_text", text } } } } }) };
        }
    }
}
