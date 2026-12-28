using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record ObstructionObjectWrite(string Name, string Prompt, string Status = "ACTIVE");
public sealed record ObstructionObjectView(Guid ObstructionObjectId, string Name, string Prompt, string Status);

public sealed class ObstructionObjectCatalog(ISetupStore store, ICurrentUser current, IClock clock)
{
    public async Task<ObstructionObjectView[]> List(CancellationToken ct)
    {
        UseCase.Admin(current);
        return (await store.List<ObstructionObject>(ct: ct)).OrderBy(o => o.Name).Select(View).ToArray();
    }

    public Task<ObstructionObjectView> Create(ObstructionObjectWrite request, CancellationToken ct) => Save(null, request, ct);
    public Task<ObstructionObjectView> Update(Guid id, ObstructionObjectWrite request, CancellationToken ct) => Save(id, request, ct);

    /// <summary>Prompts sent to the AI, in a stable order so an unchanged list keeps the monitoring fingerprint.</summary>
    internal static async Task<string[]> ActivePrompts(ISetupStore store, CancellationToken ct)
        => (await store.List<ObstructionObject>(o => o.Status == "ACTIVE", ct)).Select(o => o.Prompt).Order(StringComparer.Ordinal).ToArray();

    private Task<ObstructionObjectView> Save(Guid? id, ObstructionObjectWrite request, CancellationToken ct)
    {
        UseCase.Admin(current);
        Rules.Status(request.Status, "ACTIVE", "INACTIVE");
        var name = Rules.Text(request.Name, 100, "Name");
        var prompt = ObstructionObjectPolicy.NormalizePrompt(request.Prompt);
        return store.Transaction(async () =>
        {
            var item = id is Guid key ? UseCase.Found(await store.Find<ObstructionObject>(key, ct))
                : new ObstructionObject { ObstructionObjectId = Guid.NewGuid() };
            var others = (await store.List<ObstructionObject>(ct: ct)).Where(o => o.ObstructionObjectId != item.ObstructionObjectId).ToArray();
            if (others.Any(o => o.Prompt == prompt))
                throw new ApplicationException("OBSTRUCTION_OBJECT_DUPLICATE", "This detection prompt is already in the list.", 409);
            var otherActive = others.Count(o => o.Status == "ACTIVE");
            if (request.Status == "ACTIVE" && otherActive >= ObstructionObjectPolicy.MaxActive)
                throw new ApplicationException("OBSTRUCTION_OBJECT_LIMIT",
                    $"The AI can look for at most {ObstructionObjectPolicy.MaxActive} active objects. Deactivate one first.", 409);
            if (request.Status == "INACTIVE" && otherActive == 0 && await UsedByActiveMonitoring(ct))
                throw new ApplicationException("OBSTRUCTION_OBJECT_IN_USE",
                    "Active obstruction monitoring needs at least one active object.", 409);

            var before = id is null ? null : JsonSerializer.Serialize(View(item));
            item.Name = name;
            item.Prompt = prompt;
            item.Status = request.Status;
            if (id is null) await store.Add(item, ct); else await store.Update(item, ct);
            var result = View(item);
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId,
                Action = id is null ? "CREATE_OBSTRUCTION_OBJECT" : "UPDATE_OBSTRUCTION_OBJECT", EntityType = "ObstructionObject",
                EntityId = item.ObstructionObjectId, CreatedAt = clock.UtcNow, ResultStatus = "SUCCESS",
                OldValuesJson = before, NewValuesJson = JsonSerializer.Serialize(result) }, ct);
            return result;
        }, ct);
    }

    private async Task<bool> UsedByActiveMonitoring(CancellationToken ct)
    {
        var typeIds = (await store.List<IncidentType>(ct: ct)).Where(t => HazardRulePolicy.Mode(t.Code) == HazardRulePolicy.Obstruction)
            .Select(t => (Guid?)t.IncidentTypeId).ToArray();
        var configIds = (await store.List<MonitoringRule>(r => r.Enabled && r.OutcomeType == "INCIDENT" && typeIds.Contains(r.IncidentTypeId), ct))
            .Select(r => r.ConfigId).ToArray();
        return (await store.List<MonitoringConfiguration>(c => c.Status == "ACTIVE" && configIds.Contains(c.ConfigId), ct)).Count > 0;
    }

    private static ObstructionObjectView View(ObstructionObject item) => new(item.ObstructionObjectId, item.Name, item.Prompt, item.Status);
}
