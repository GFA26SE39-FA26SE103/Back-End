using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record TaskTypeSelection(Guid[] TaskTypeIds);

public sealed class TaskTypeMappings(ISetupStore store, ICurrentUser current)
{
    internal static async Task<bool> AllowsEvent(ISetupStore db, Guid? eventId, Guid taskId, CancellationToken ct)
        => eventId is Guid id && await db.Count<OperationalEventTypeTaskType>(
            m => m.EventTypeId == id && m.TaskTypeId == taskId, ct) == 1;

    private static async Task<Guid[]> Ids(ISetupStore db, Guid id, bool incident, CancellationToken ct)
        => incident
            ? (await db.List<IncidentTypeTaskType>(m => m.IncidentTypeId == id, ct)).Select(m => m.TaskTypeId).ToArray()
            : (await db.List<OperationalEventTypeTaskType>(m => m.EventTypeId == id, ct)).Select(m => m.TaskTypeId).ToArray();

    internal static async Task<HashSet<string>> ActiveEventCodes(ISetupStore db, Guid id, CancellationToken ct)
    {
        var ids = await Ids(db, id, false, ct);
        return (await db.List<TaskType>(t => t.Status == "ACTIVE" && ids.Contains(t.TaskTypeId), ct))
            .Select(t => t.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static async Task EnsureActive(ISetupStore db, Guid id, bool incident, CancellationToken ct)
    {
        var ids = await Ids(db, id, incident, ct);
        if (ids.Length > 0 && await db.Count<TaskType>(t => ids.Contains(t.TaskTypeId) && t.Status == "ACTIVE", ct) != ids.Length)
            throw new ApplicationException("TASK_TYPE_INACTIVE", "Activate the linked task types first.", 409);
    }

    private async Task<string> Parent(Guid id, bool incident, CancellationToken ct)
        => incident ? UseCase.Found(await store.Find<IncidentType>(id, ct)).Code
                    : UseCase.Found(await store.Find<OperationalEventType>(id, ct)).Code;

    public async Task<TaskTypeSelection> Get(Guid id, bool incident, CancellationToken ct)
    {
        UseCase.Admin(current);
        await Parent(id, incident, ct);
        return new(await Ids(store, id, incident, ct));
    }

    public Task<TaskTypeSelection> Replace(Guid id, bool incident, TaskTypeSelection input, CancellationToken ct)
    {
        UseCase.Admin(current);
        var ids = input.TaskTypeIds;
        if (ids is null || ids.Length > 100 || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new ApplicationException("INVALID_TASK_TYPES", "Select at most 100 distinct task types.", 422);
        return store.Transaction(async () =>
        {
            var code = await Parent(id, incident, ct);
            var types = ids.Length == 0 ? new List<TaskType>() :
                await store.List<TaskType>(t => ids.Contains(t.TaskTypeId) && t.Status == "ACTIVE", ct);
            if (types.Count != ids.Length)
                throw new ApplicationException("TASK_TYPE_INACTIVE", "Select existing active task types.", 422);
            var codes = types.Select(t => t.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (incident)
            {
                if (code == FallenPersonIncidents.IncidentTypeCode && !codes.SetEquals([FallenPersonIncidents.ResponseTaskTypeCode]))
                    throw new ApplicationException("FALLEN_PERSON_TASK_REQUIRED", "Fallen Person requires TT-16 only.", 422);
                if (codes.Contains("TT-13") && !codes.Contains("TT-12"))
                    throw new ApplicationException("TASK_TYPE_PAIR_REQUIRED", "Electrical hazard resolution also requires TT-12 isolation.", 422);
                var links = await store.List<IncidentTypeTaskType>(m => m.IncidentTypeId == id, ct);
                foreach (var link in links.Where(m => !ids.Contains(m.TaskTypeId))) await store.Remove(link, ct);
                foreach (var task in ids.Except(links.Select(m => m.TaskTypeId)))
                    await store.Add(new IncidentTypeTaskType { IncidentTypeId = id, TaskTypeId = task }, ct);
            }
            else
            {
                var policies = await store.List<SlaPolicy>(p => p.EventTypeId == id && p.IsEnabled, ct);
                var keys = policies.Select(p => p.PolicyId).ToArray();
                if (keys.Length > 0 && (await store.List<SlaPolicyAction>(a => a.IsEnabled && keys.Contains(a.PolicyId), ct))
                    .Any(a => a.ActionType == "CREATE_OPERATIONAL_TASK" && OperationalResponsePolicies.TaskCode(a) is string task && !codes.Contains(task)))
                    throw new ApplicationException("TASK_TYPE_IN_USE", "Change the active response policy before removing its task type.", 409);
                var links = await store.List<OperationalEventTypeTaskType>(m => m.EventTypeId == id, ct);
                foreach (var link in links.Where(m => !ids.Contains(m.TaskTypeId))) await store.Remove(link, ct);
                foreach (var task in ids.Except(links.Select(m => m.TaskTypeId)))
                    await store.Add(new OperationalEventTypeTaskType { EventTypeId = id, TaskTypeId = task }, ct);
            }
            return input;
        }, ct);
    }
}
