using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>
/// BR-21: designated mitigation Tasks. TT-12 isolates a hazard; TT-16 is the response to a fallen person, so its
/// MANUAL verification records when help reached the person. Submission alone never mitigates an Incident.
/// </summary>
public sealed class IncidentMitigation(ISetupStore store)
{
    public static readonly IReadOnlySet<string> MitigationTaskTypeCodes = new HashSet<string> { "TT-12", "TT-16" };
    public static bool IsMitigation(string? taskTypeCode) => taskTypeCode is not null && MitigationTaskTypeCodes.Contains(taskTypeCode);

    public async Task AfterManualTaskVerified(WorkTask task, Guid actorUserId, CancellationToken ct)
    {
        if (task.OriginType != TaskOrigin.Incident || task.IncidentId is not { } incidentId
            || task.Status != WorkTaskStatus.Verified || task.VerificationMode != TaskVerificationMode.Manual
            || task.VerifiedByUserId != actorUserId || task.VerifiedAt is not { } verifiedAt
            || task.TaskTypeId is not { } taskTypeId) return;
        var taskTypeCode = (await store.Find<TaskType>(taskTypeId, ct))?.Code;
        if (!IsMitigation(taskTypeCode)) return;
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
