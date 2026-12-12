using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record TaskTypeSpecialtyRuleView(Guid TaskTypeId, string Code, string Name, Guid? RequiredSpecialtyId,
    bool AnySpecialty, Guid[] SpecialtyIds, bool UsesDefault, DateTime? UpdatedAt);
public sealed record TaskTypeSpecialtyRuleSaveRequest(bool AnySpecialty, Guid[]? SpecialtyIds);

/// <summary>Admin view and edit of which specialties take each TaskType; every change is audited.</summary>
public sealed class TaskTypeSpecialtyRules(ISetupStore store, ICurrentUser current, IClock clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static bool Allows(TaskType type, Guid? specialtyId) =>
        type.RequiredSpecialtyId is null || type.RequiredSpecialtyId == specialtyId;

    public async Task<TaskTypeSpecialtyRuleView[]> List(CancellationToken ct)
    {
        UseCase.Admin(current);
        return (await store.List<TaskType>(ct: ct)).OrderBy(t => t.Code).Select(View).ToArray();
    }

    public async Task<TaskTypeSpecialtyRuleView> Save(Guid taskTypeId, TaskTypeSpecialtyRuleSaveRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        var ids = request.SpecialtyIds ?? [];
        if (ids.Length != (request.AnySpecialty ? 0 : 1) || ids.Contains(Guid.Empty))
            throw new ApplicationException("TASK_TYPE_SPECIALTY_REQUIRED", "Choose one specialty or Any specialty.", 422);
        return await store.Transaction(async () =>
        {
            var type = UseCase.Found(await store.Find<TaskType>(taskTypeId, ct));
            var before = View(type);
            type.RequiredSpecialtyId = request.AnySpecialty ? null : ids[0];
            await TaskTypeCatalog.ValidateSpecialty(store, type.RequiredSpecialtyId, ct);
            await store.Update(type, ct);
            var rule = View(type);
            var now = clock.UtcNow;
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "UPDATE_TASK_TYPE_SPECIALTIES",
                EntityType = "TaskType", EntityId = type.TaskTypeId, CreatedAt = now, ResultStatus = "SUCCESS",
                OldValuesJson = JsonSerializer.Serialize(before, Json), NewValuesJson = JsonSerializer.Serialize(new { entityName = type.Name, rule.AnySpecialty, rule.SpecialtyIds }, Json) }, ct);
            return rule;
        }, ct);
    }

    private static TaskTypeSpecialtyRuleView View(TaskType type)
    {
        return new(type.TaskTypeId, type.Code, type.Name, type.RequiredSpecialtyId, type.RequiredSpecialtyId is null,
            type.RequiredSpecialtyId is Guid id ? [id] : [], false, null);
    }
}
