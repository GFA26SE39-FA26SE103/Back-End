using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Infrastructure.Ai;

public sealed class RecommendationSettingsRequest
{
    public required string Revision { get; init; }
    public required string? Model { get; init; }
    public required string? ReasoningEffort { get; init; }
    public string? ApiKey { get; init; }
    public bool UseDefaultKey { get; init; }
}

public sealed record RecommendationSettingsView(string Revision, string? Model, string? DefaultModel,
    string? ReasoningEffort, string KeySource, bool HasDefaultKey,
    Dictionary<string, string[]> Models, DateTime? UpdatedAt);

public sealed class RecommendationSettings(ISetupStore store, ICurrentUser user, IClock clock,
    IOptions<RecommendationAiOptions> defaults, IDataProtectionProvider protection)
{
    private const string Model = "Recommendation.Model", Effort = "Recommendation.ReasoningEffort", Key = "Recommendation.ApiKey";
    private readonly IDataProtector protector = protection.CreateProtector("FA26SE103.Recommendation.ApiKey.v1");
    private static readonly string[] Efforts = ["low", "medium", "high"];
    private static string[] SupportedEfforts(string model) =>
        model.StartsWith("gpt-4", StringComparison.Ordinal) ? [] : Efforts;

    private Task<List<SystemSetting>> Rows(CancellationToken ct) =>
        store.List<SystemSetting>(s => s.SettingKey == Model || s.SettingKey == Effort || s.SettingKey == Key, ct);

    private static string? Value(List<SystemSetting> rows, string key) =>
        rows.SingleOrDefault(s => s.SettingKey == key)?.SettingValue;

    private static string Revision(List<SystemSetting> rows) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            rows.OrderBy(s => s.SettingKey).Select(s => new { s.SettingId, s.SettingValue, s.UpdatedAt })))));

    private string? ReadKey(List<SystemSetting> rows)
    {
        if (Value(rows, Key) is not { } encrypted) return defaults.Value.ApiKey;
        try { return protector.Unprotect(encrypted); }
        catch (CryptographicException) { throw new AppError("AI_KEY_UNREADABLE", "Replace the saved API key or use the server default.", 503); }
    }

    public async Task<RecommendationSettingsView> Get(CancellationToken ct)
    {
        UseCase.Admin(user);
        return View(await Rows(ct));
    }

    private RecommendationSettingsView View(List<SystemSetting> rows)
    {
        var source = Value(rows, Key) != null ? "custom" : "default";
        try { _ = ReadKey(rows); }
        catch (AppError e) when (e.Code == "AI_KEY_UNREADABLE") { source = "unreadable"; }
        return new(Revision(rows), Value(rows, Model), defaults.Value.Model, Value(rows, Effort), source,
            !string.IsNullOrWhiteSpace(defaults.Value.ApiKey),
            new[] { defaults.Value.Model, Value(rows, Model) }.OfType<string>().Distinct()
                .ToDictionary(m => m, SupportedEfforts), rows.Max(s => (DateTime?)s.UpdatedAt));
    }

    internal async Task<RecommendationAiOptions> Resolve(CancellationToken ct)
    {
        try { return Resolve(await Rows(ct), null); }
        catch (AppError)
        {
            throw new AppError("RECOMMENDATION_AI_SETTINGS_INVALID", "AI recommendation settings are unavailable.", 503);
        }
    }

    private RecommendationAiOptions Resolve(List<SystemSetting> rows, RecommendationSettingsRequest? change)
    {
        var model = (change == null ? Value(rows, Model) : change.Model) ?? defaults.Value.Model;
        var effort = change == null ? Value(rows, Effort) : change.ReasoningEffort;
        if (change?.Model != null && !RecommendationModelCatalog.IsTextModel(change.Model))
            throw new AppError("AI_MODEL_INVALID", "Choose a supported model.", 422);
        if (effort != null && (model == null || !SupportedEfforts(model).Contains(effort)))
            throw new AppError("AI_EFFORT_INVALID", "Choose a supported reasoning effort for this model.", 422);
        return new RecommendationAiOptions
        {
            ApiKey = SelectKey(rows, change?.ApiKey, change?.UseDefaultKey == true),
            Model = model, ReasoningEffort = effort, TimeoutSeconds = defaults.Value.TimeoutSeconds
        };
    }

    private string? SelectKey(List<SystemSetting> rows, string? replacement, bool useDefault)
    {
        if (replacement != null && (useDefault || replacement.Length is < 8 or > 1024 ||
            replacement.Any(c => c < '!' || c > '~')))
            throw new AppError("AI_KEY_INVALID", "Enter a valid API key.", 422);
        return useDefault ? defaults.Value.ApiKey : replacement ?? ReadKey(rows);
    }

    internal async Task<string> CatalogKey(ModelListRequest input, CancellationToken ct)
    {
        UseCase.Admin(user);
        var key = SelectKey(await Rows(ct), input.ApiKey, input.UseDefaultKey);
        if (string.IsNullOrWhiteSpace(key)) throw new AppError("AI_KEY_MISSING", "Set an API key to load models.", 422);
        return key;
    }

    public async Task<RecommendationSettingsView> Validate(RecommendationSettingsRequest request,
        OpenAiRecommendationModel client, bool save, CancellationToken ct)
    {
        UseCase.Admin(user);
        var rows = await Rows(ct);
        void CheckRevision(List<SystemSetting> current)
        {
            if (request.Revision != Revision(current))
                throw new AppError("SETTINGS_CHANGED", "AI settings changed. Reload before saving.");
        }
        CheckRevision(rows);
        var candidate = Resolve(rows, request);
        // Never hold a SQL transaction open during a provider request.
        await client.Probe(candidate, ct);
        if (!save) return View(rows);

        await store.Transaction(async () =>
        {
            var current = await Rows(ct);
            CheckRevision(current);
            var before = View(current);
            var now = clock.UtcNow;
            async Task Write(string name, string? value)
            {
                var row = current.SingleOrDefault(s => s.SettingKey == name);
                if (value == null)
                {
                    if (row != null) await store.Remove(row, ct);
                    return;
                }
                if (row?.SettingValue == value) return;
                var create = row == null;
                row ??= new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = name };
                row.SettingValue = value;
                row.ValueType = name == Key ? "ENCRYPTED" : "STRING";
                row.UpdatedAt = now;
                row.UpdatedByUserId = user.UserId;
                if (create) await store.Add(row, ct);
                else await store.Update(row, ct);
            }
            await Write(Model, request.Model);
            await Write(Effort, request.ReasoningEffort);
            if (request.UseDefaultKey) await Write(Key, null);
            else if (request.ApiKey != null) await Write(Key, protector.Protect(request.ApiKey));
            string Audit(string? model, string? effort, string source, bool replaced) =>
                JsonSerializer.Serialize(new { model = model ?? "Server default", reasoningEffort = effort ?? "Model default",
                    credentialSource = source, keyReplaced = replaced });
            await store.Add(new AuditLog
            {
                AuditLogId = Guid.NewGuid(), UserId = user.UserId, Action = "UPDATE_RECOMMENDATION_SETTINGS",
                EntityType = "SystemSetting", CreatedAt = now, ResultStatus = "SUCCESS",
                OldValuesJson = Audit(before.Model, before.ReasoningEffort, before.KeySource, false),
                NewValuesJson = Audit(request.Model, request.ReasoningEffort,
                    request.UseDefaultKey ? "default" : request.ApiKey != null ? "custom" : before.KeySource, request.ApiKey != null)
            }, ct);
            return true;
        }, ct);
        return await Get(ct);
    }
}
