using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>
/// Manual verification of the designated Fallen Person response records the mitigation milestone.
/// The mapping ID, not a display code, identifies this task across catalog versions.
/// </summary>
public sealed class IncidentMitigation(ISetupStore store)
{
    internal static async Task<Guid?> ResponseId(ISetupStore store, CancellationToken ct)
    {
        var types = await store.List<IncidentType>(t => t.Code == FallenPersonIncidents.IncidentTypeCode, ct);
        if (types.Count != 1) return null;
        var id = types[0].IncidentTypeId;
        var links = await store.List<IncidentTypeTaskType>(m => m.IncidentTypeId == id, ct);
        return links.Count == 1 ? links[0].TaskTypeId : null;
    }

    public async Task AfterManualTaskVerified(WorkTask task, Guid actorUserId, CancellationToken ct)
    {
        if (task.OriginType != TaskOrigin.Incident || task.IncidentId is not { } incidentId
            || task.Status != WorkTaskStatus.Verified || task.VerificationMode != TaskVerificationMode.Manual
            || task.VerifiedByUserId != actorUserId || task.VerifiedAt is not { } verifiedAt
            || task.TaskTypeId is not { } taskTypeId) return;
        var taskTypeCode = (await store.Find<TaskType>(taskTypeId, ct))?.Code;
        if (taskTypeCode is null || taskTypeId != await ResponseId(store, ct)) return;
        var incident = await store.Find<Incident>(incidentId, ct);
        if (incident is null || incident.ZoneId != task.ZoneId || incident.MitigatedAt is not null
            || incident.ClosedAt is not null || incident.Status is "CLOSED" or "DISMISSED") return;

        // The caller's verification transaction owns both writes and the audit. Keep resolution/SLA independent.
        incident.MitigatedAt = verifiedAt;
        // Preserve UpdatedAt as the original concurrency token; the store advances it on update.
        await store.Update(incident, ct);
        await store.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(), UserId = actorUserId, Action = "MITIGATE_INCIDENT",
            EntityType = "Incident", EntityId = incidentId, Reason = $"{taskTypeCode}_MANUAL_VERIFIED",
            OldValuesJson = "{\"mitigatedAt\":null}",
            NewValuesJson = JsonSerializer.Serialize(new { entityName = incident.Title, taskName = task.Title, mitigatedAt = verifiedAt, taskId = task.TaskId, taskTypeCode }),
            CreatedAt = verifiedAt, ResultStatus = "SUCCESS"
        }, ct);
    }
}
