using System.Text.Json;
using System.Text.Json.Serialization;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record TaskTypeWrite(string Name, string? Description, [property: JsonRequired] Guid? RequiredSpecialtyId, string Status);

public sealed class TaskTypeCatalog(ISetupStore store, ICurrentUser current, IClock clock)
{
    internal const string ManualCategory = "Manual";

    public Task<ResponseTaskTypeView> Create(TaskTypeWrite request, CancellationToken ct) => Save(null, request, ct);
    public Task<ResponseTaskTypeView> Update(Guid id, TaskTypeWrite request, CancellationToken ct) => Save(id, request, ct);

    internal static async Task ValidateSpecialty(ISetupStore store, Guid? specialty, CancellationToken ct)
    {
        if (specialty is Guid id && (id == Guid.Empty || await store.Find<StaffSpecialty>(id, ct) is null))
            throw new ApplicationException("STAFF_SPECIALTY_NOT_FOUND", "The selected specialty does not exist.", 422);
    }

    private Task<ResponseTaskTypeView> Save(Guid? id, TaskTypeWrite request, CancellationToken ct)
    {
        UseCase.Admin(current);
        Rules.Status(request.Status, "ACTIVE", "INACTIVE");
        var name = Rules.Text(request.Name, 200, "Name").Trim();
        Rules.Optional(request.Description, 1000, "Description");
        return store.Transaction(async () =>
        {
            var type = id is Guid key ? UseCase.Found(await store.Find<TaskType>(key, ct))
                : new TaskType { TaskTypeId = Guid.NewGuid(), Code = $"CUSTOM-{Guid.NewGuid():N}".ToUpperInvariant(), SourceCategory = ManualCategory };
            await ValidateSpecialty(store, request.RequiredSpecialtyId, ct);
            if (id is null && await store.Count<TaskType>(_ => true, ct) >= 500)
                throw new ApplicationException("TASK_TYPE_LIMIT", "The task type catalogue is full.", 409);
            if ((await store.List<TaskType>(t => t.Name == name, ct)).Any(t => t.TaskTypeId != type.TaskTypeId))
                throw new ApplicationException("TASK_TYPE_DUPLICATE", "This task type name is already in use.", 409);
            if (id is not null && type.Status == "ACTIVE" && request.Status == "INACTIVE")
                await CheckDependencies(type.TaskTypeId, type.Code, ct);

            var before = id is null ? null : JsonSerializer.Serialize(View(type));
            type.Name = name;
            type.Description = request.Description?.Trim();
            type.RequiredSpecialtyId = request.RequiredSpecialtyId;
            type.Status = request.Status;
            if (id is null) await store.Add(type, ct);
            else await store.Update(type, ct);
            var result = View(type);
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId,
                Action = id is null ? "CREATE_TASK_TYPE" : "UPDATE_TASK_TYPE", EntityType = "TaskType",
                EntityId = type.TaskTypeId, CreatedAt = clock.UtcNow, ResultStatus = "SUCCESS",
                OldValuesJson = before, NewValuesJson = JsonSerializer.Serialize(result) }, ct);
            return result;
        }, ct);
    }

    private async Task CheckDependencies(Guid id, string code, CancellationToken ct)
    {
        var incidents = await store.List<IncidentType>(i => i.Status == "ACTIVE", ct);
        var incidentLinks = await store.List<IncidentTypeTaskType>(m => m.TaskTypeId == id, ct);
        if (incidents.Any(i => incidentLinks.Any(m => m.IncidentTypeId == i.IncidentTypeId)))
            throw new ApplicationException("TASK_TYPE_IN_USE", "An active incident type requires this task type.", 409);
        var eventLinks = await store.List<OperationalEventTypeTaskType>(m => m.TaskTypeId == id, ct);
        if (eventLinks.Count > 0 && (await store.List<OperationalEventType>(e => e.Status == "ACTIVE", ct))
            .Any(e => eventLinks.Any(m => m.EventTypeId == e.EventTypeId)))
            throw new ApplicationException("TASK_TYPE_IN_USE", "An active event type references this task type.", 409);
        var policies = await store.List<SlaPolicy>(p => p.IsEnabled && p.ProblemDomain == SlaPolicyRules.OperationalEventDomain, ct);
        var policyIds = policies.Select(p => p.PolicyId).ToArray();
        var actions = await store.List<SlaPolicyAction>(a => a.IsEnabled && policyIds.Contains(a.PolicyId), ct);
        if (actions.Any(a => string.Equals(OperationalResponsePolicies.TaskCode(a), code, StringComparison.OrdinalIgnoreCase)))
            throw new ApplicationException("TASK_TYPE_IN_USE", "An active response policy uses this task type. Change the policy first.", 409);
    }

    internal static ResponseTaskTypeView View(TaskType type) =>
        new(type.TaskTypeId, type.Code, type.Name, type.Description, type.RequiredSpecialtyId, type.Status);
}
