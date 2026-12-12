using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>Which Staff specialties may take a TaskType: any specialty, or a chosen set.</summary>
public sealed record TaskSpecialtyRule(bool AnySpecialty, IReadOnlyCollection<Guid> SpecialtyIds)
{
    public bool Allows(Guid? staffSpecialtyId) => AnySpecialty || staffSpecialtyId is { } id && SpecialtyIds.Contains(id);
}

/// <summary>
/// Eligible specialties per TaskType, editable by the Admin on the SLA policies page and kept in SystemSetting
/// (no schema change). Without a saved rule a TaskType keeps its catalogue specialty, except the fallen-person
/// response (TT-16), which any on-shift Staff member nearby may take.
/// </summary>
public static class TaskSpecialtyRules
{
    public const string KeyPrefix = "task_type.eligible_specialties.";
    public static readonly IReadOnlySet<string> DefaultAnySpecialtyCodes = new HashSet<string>(StringComparer.Ordinal) { "TT-16" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Saved(bool AnySpecialty, Guid[]? SpecialtyIds);

    public static string Key(Guid taskTypeId) => KeyPrefix + taskTypeId.ToString("D");

    public static TaskSpecialtyRule Default(TaskType type) => DefaultAnySpecialtyCodes.Contains(type.Code)
        ? new(true, [])
        : new(false, type.RequiredSpecialtyId == Guid.Empty ? [] : [type.RequiredSpecialtyId]);

    public static TaskSpecialtyRule? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(value, Json);
            if (saved is null) return null;
            var ids = (saved.SpecialtyIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
            return saved.AnySpecialty || ids.Length > 0 ? new(saved.AnySpecialty, saved.AnySpecialty ? [] : ids) : null;
        }
        catch (JsonException) { return null; }
    }

    public static string Serialize(TaskSpecialtyRule rule)
        => JsonSerializer.Serialize(new Saved(rule.AnySpecialty, rule.AnySpecialty ? [] : rule.SpecialtyIds.ToArray()), Json);

    public static async Task<TaskSpecialtyRule> Load(ISetupStore store, TaskType type, CancellationToken ct)
    {
        var key = Key(type.TaskTypeId);
        var row = (await store.List<SystemSetting>(s => s.SettingKey == key, ct)).SingleOrDefault();
        return Parse(row?.SettingValue) ?? Default(type);
    }
}

public sealed record TaskTypeSpecialtyRuleView(Guid TaskTypeId, string Code, string Name, Guid RequiredSpecialtyId,
    bool AnySpecialty, Guid[] SpecialtyIds, bool UsesDefault, DateTime? UpdatedAt);
public sealed record TaskTypeSpecialtyRuleSaveRequest(bool AnySpecialty, Guid[]? SpecialtyIds);

/// <summary>Admin view and edit of which specialties take each TaskType; every change is audited.</summary>
public sealed class TaskTypeSpecialtyRules(ISetupStore store, ICurrentUser current, IClock clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<TaskTypeSpecialtyRuleView[]> List(CancellationToken ct)
    {
        UseCase.Admin(current);
        var types = await store.List<TaskType>(null, ct);
        var rows = (await store.List<SystemSetting>(s => s.SettingKey.StartsWith(TaskSpecialtyRules.KeyPrefix), ct))
            .ToDictionary(s => s.SettingKey, StringComparer.Ordinal);
        return types.OrderBy(t => t.Code, StringComparer.Ordinal).Select(type => View(type, rows.GetValueOrDefault(TaskSpecialtyRules.Key(type.TaskTypeId)))).ToArray();
    }

    public async Task<TaskTypeSpecialtyRuleView> Save(Guid taskTypeId, TaskTypeSpecialtyRuleSaveRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        var ids = (request.SpecialtyIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (!request.AnySpecialty && ids.Length == 0)
            throw new ApplicationException("TASK_TYPE_SPECIALTY_REQUIRED", "Choose at least one Staff specialty, or allow any specialty.", 422);
        return await store.Transaction(async () =>
        {
            var type = UseCase.Found(await store.Find<TaskType>(taskTypeId, ct));
            if (!request.AnySpecialty)
            {
                var known = (await store.List<StaffSpecialty>(s => ids.Contains(s.SpecialtyId), ct)).Select(s => s.SpecialtyId).ToHashSet();
                if (ids.Any(id => !known.Contains(id)))
                    throw new ApplicationException("STAFF_SPECIALTY_NOT_FOUND", "A selected Staff specialty does not exist.", 422);
            }
            var key = TaskSpecialtyRules.Key(type.TaskTypeId);
            var row = (await store.List<SystemSetting>(s => s.SettingKey == key, ct)).SingleOrDefault();
            var before = TaskSpecialtyRules.Parse(row?.SettingValue) ?? TaskSpecialtyRules.Default(type);
            var rule = new TaskSpecialtyRule(request.AnySpecialty, request.AnySpecialty ? [] : ids);
            var now = clock.UtcNow;
            var isNew = row is null;
            row ??= new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = key };
            row.SettingValue = TaskSpecialtyRules.Serialize(rule);
            row.ValueType = "STRING";
            row.UpdatedByUserId = current.UserId;
            row.UpdatedAt = now;
            if (isNew) await store.Add(row, ct);
            else await store.Update(row, ct);
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "UPDATE_TASK_TYPE_SPECIALTIES",
                EntityType = "TaskType", EntityId = type.TaskTypeId, CreatedAt = now, ResultStatus = "SUCCESS",
                OldValuesJson = JsonSerializer.Serialize(before, Json), NewValuesJson = JsonSerializer.Serialize(new { entityName = type.Name, rule.AnySpecialty, rule.SpecialtyIds }, Json) }, ct);
            return View(type, row);
        }, ct);
    }

    private static TaskTypeSpecialtyRuleView View(TaskType type, SystemSetting? row)
    {
        var saved = TaskSpecialtyRules.Parse(row?.SettingValue);
        var rule = saved ?? TaskSpecialtyRules.Default(type);
        return new(type.TaskTypeId, type.Code, type.Name, type.RequiredSpecialtyId, rule.AnySpecialty, rule.SpecialtyIds.ToArray(),
            saved is null, saved is null ? null : row!.UpdatedAt);
    }
}
