using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record IncidentDismissRequest([Required, MaxLength(2000)] string Reason);

public sealed record IncidentActionView(Guid IncidentId, string Status, string? StatusReason,
    DateTime? ClosedAt, DateTime? MitigatedAt, DateTime UpdatedAt)
{
    /// <summary>Unresolved corrective Tasks cancelled by a dismissal (BR-60).</summary>
    public Guid[] CancelledTaskIds { get; init; } = [];
}

/// <summary>L3: one Task of an Incident; closure waits for every mandatory one to be VERIFIED (BR-22).</summary>
public sealed record IncidentTaskView(Guid TaskId, string Title, string Status, bool IsMandatory, string? VerificationMode, string? AssigneeName, DateTime? VerifiedAt,
    string? TaskTypeCode = null, bool IsMitigation = false);
/// <summary>L3: Operator Incident board row. Mitigation (BR-21) and closure (BR-22) are separate milestones.</summary>
public sealed record IncidentListView(Guid IncidentId, string Title, string? Description, string SourceType, string? IncidentTypeCode, string? IncidentTypeName,
    Guid ZoneId, string ZoneName, string Status, string? StatusReason, DateTime CreatedAt, DateTime UpdatedAt, DateTime? ClosedAt, DateTime? MitigatedAt,
    DateTime? ResolutionDeadlineAt, string? SlaPriorityCode, bool IsOpen, int MandatoryTasks, int VerifiedMandatoryTasks, IncidentTaskView[] Tasks, Guid? StaffReportId = null)
{
    /// <summary>Camera source of an AI-originated (FALLEN_PERSON) Incident; null for StaffReport Incidents.</summary>
    public IncidentDetectionView? Detection { get; init; }
}

public sealed class IncidentActions(ISetupStore store, ICurrentUser current, IClock clock, ITaskEvidenceStorage? evidence = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] EndedStatuses = ["CLOSED", "DISMISSED"];
    public const int ListLimit = 200;

    /// <summary>state = open (default) | ended | all; newest first, at most <see cref="ListLimit"/> rows.</summary>
    public async Task<IncidentListView[]> List(string? state, CancellationToken ct)
    {
        ReadAccess();
        var filter = string.IsNullOrWhiteSpace(state) ? "open" : state.Trim().ToLowerInvariant();
        Rules.Status(filter, "open", "ended", "all");
        var incidents = filter switch
        {
            "open" => await store.List<Incident>(i => i.ClosedAt == null && !EndedStatuses.Contains(i.Status), ct),
            "ended" => await store.List<Incident>(i => i.ClosedAt != null || EndedStatuses.Contains(i.Status), ct),
            _ => await store.List<Incident>(ct: ct)
        };
        return await Views(incidents.OrderByDescending(i => i.CreatedAt).Take(ListLimit).ToList(), ct);
    }

    public async Task<IncidentListView> Get(Guid incidentId, CancellationToken ct)
    {
        ReadAccess();
        var incident = UseCase.Found(await store.Find<Incident>(incidentId, ct));
        return (await Views([incident], ct)).Single();
    }

    private async Task<IncidentListView[]> Views(List<Incident> incidents, CancellationToken ct)
    {
        if (incidents.Count == 0) return [];
        var ids = incidents.Select(i => i.IncidentId).ToList();
        var typeIds = incidents.Select(i => i.IncidentTypeId).Distinct().ToList();
        var zoneIds = incidents.Select(i => i.ZoneId).Distinct().ToList();
        var types = (await store.List<IncidentType>(t => typeIds.Contains(t.IncidentTypeId), ct)).ToDictionary(t => t.IncidentTypeId);
        var zones = (await store.List<Zone>(z => zoneIds.Contains(z.ZoneId), ct)).ToDictionary(z => z.ZoneId, z => z.Name);
        var tasks = await store.List<WorkTask>(t => t.IncidentId != null && ids.Contains(t.IncidentId.Value), ct);
        var assigneeIds = tasks.Where(t => t.CurrentAssigneeUserId != null).Select(t => t.CurrentAssigneeUserId!.Value).Distinct().ToList();
        var names = (await store.List<UserAccount>(u => assigneeIds.Contains(u.UserId), ct)).ToDictionary(u => u.UserId, u => u.FullName);
        var taskTypeIds = tasks.Where(t => t.TaskTypeId != null).Select(t => t.TaskTypeId!.Value).Distinct().ToList();
        var taskTypeCodes = (await store.List<TaskType>(t => taskTypeIds.Contains(t.TaskTypeId), ct)).ToDictionary(t => t.TaskTypeId, t => t.Code);
        // Only AI-originated Incidents have a detection row; never touch that table otherwise (it may not be migrated yet).
        var aiIds = incidents.Where(i => i.SourceType == FallenPersonIncidents.SourceType).Select(i => i.IncidentId).ToList();
        var detections = aiIds.Count == 0 ? new Dictionary<Guid, IncidentDetection>() : (await store.List<IncidentDetection>(d => aiIds.Contains(d.IncidentId), ct)).ToDictionary(d => d.IncidentId);
        var cameraIds = detections.Values.Select(d => d.CameraId).Distinct().ToList();
        var cameras = cameraIds.Count == 0 ? new Dictionary<Guid, string>() : (await store.List<Camera>(c => cameraIds.Contains(c.CameraId), ct)).ToDictionary(c => c.CameraId, c => c.Name);
        return incidents.Select(i =>
        {
            var own = tasks.Where(t => t.IncidentId == i.IncidentId).OrderByDescending(t => t.IsMandatory).ThenBy(t => t.CreatedAt)
                .Select(t => new IncidentTaskView(t.TaskId, t.Title, t.Status, t.IsMandatory, t.VerificationMode,
                    t.CurrentAssigneeUserId is { } id ? names.GetValueOrDefault(id) : null, t.VerifiedAt,
                    t.TaskTypeId is { } typeId ? taskTypeCodes.GetValueOrDefault(typeId) : null,
                    // BR-21 / K5: TT-12 and TT-16 are the designated mitigation Tasks (IncidentMitigation).
                    t.TaskTypeId is { } mitigationTypeId && IncidentMitigation.IsMitigation(taskTypeCodes.GetValueOrDefault(mitigationTypeId)))).ToArray();
            var type = types.GetValueOrDefault(i.IncidentTypeId);
            return new IncidentListView(i.IncidentId, i.Title, i.Description, i.SourceType, type?.Code, type?.Name, i.ZoneId, zones.GetValueOrDefault(i.ZoneId) ?? "",
                i.Status, i.StatusReason, i.CreatedAt, i.UpdatedAt, i.ClosedAt, i.MitigatedAt, i.ResolutionDeadlineAt,
                IncidentSlaPolicyService.ReadSnapshot(i.SlaSnapshotJson)?.PriorityCode, i.ClosedAt is null && !EndedStatuses.Contains(i.Status),
                own.Count(t => t.IsMandatory), own.Count(t => t.IsMandatory && t.Status == WorkTaskStatus.Verified), own, i.StaffReportId)
            {
                Detection = detections.GetValueOrDefault(i.IncidentId) is { } d
                    ? new IncidentDetectionView(d.CameraId, cameras.GetValueOrDefault(d.CameraId) ?? "", d.DetectedAt, d.LastObservedAt, d.EndedAt,
                        d.Confidence, d.DetectionMethod, d.EvidenceUrl is not null)
                    : null
            };
        }).ToArray();
    }

    /// <summary>Evidence frame captured by the Fallen Person AI when the episode opened (BR-51).</summary>
    public async Task<EvidenceFile> Evidence(Guid incidentId, CancellationToken ct)
    {
        ReadAccess();
        var incident = UseCase.Found(await store.Find<Incident>(incidentId, ct));
        if (incident.SourceType != FallenPersonIncidents.SourceType || evidence is null)
            throw new ApplicationException("NOT_FOUND", "The Incident has no detection evidence.", 404);
        var detection = await store.Find<IncidentDetection>(incidentId, ct);
        if (detection?.EvidenceUrl is not { } token)
            throw new ApplicationException("NOT_FOUND", "The Incident has no detection evidence.", 404);
        return await evidence.Open(incidentId, token, ct)
            ?? throw new ApplicationException("NOT_FOUND", "The Incident has no detection evidence.", 404);
    }

    private void ReadAccess()
    {
        if (current.Role is not ("OPERATOR" or "MANAGER"))
            throw new ApplicationException("FORBIDDEN", "Incident read access requires an Operator or Manager.", 403);
    }

    public Task<IncidentActionView> Dismiss(Guid incidentId, IncidentDismissRequest request, CancellationToken ct)
    {
        UseCase.Operator(current);
        var reason = request.Reason?.Trim() ?? "";
        if (reason.Length == 0)
            throw new ApplicationException("INCIDENT_DISMISS_REASON_REQUIRED", "A reason is required to dismiss an incident.", 422);
        if (reason.Length > 2000)
            throw new ApplicationException("INCIDENT_DISMISS_REASON_TOO_LONG", "The dismissal reason must be 2000 characters or fewer.", 422);

        return store.Transaction(async () =>
        {
            var incident = UseCase.Found(await store.Find<Incident>(incidentId, ct));
            if (incident.ClosedAt is not null || EndedStatuses.Contains(incident.Status))
                throw new ApplicationException("INCIDENT_ALREADY_ENDED", "The incident has already ended.");

            var before = State(incident);
            var now = clock.UtcNow;
            incident.Status = "DISMISSED";
            incident.StatusReason = reason;
            incident.ClosedAt = now;
            await store.Update(incident, ct);
            var cancelled = await CancelUnresolvedTasks(incident, reason, now, ct);
            await store.Add(new AuditLog
            {
                AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "DISMISS_INCIDENT",
                EntityType = "Incident", EntityId = incident.IncidentId,
                OldValuesJson = JsonSerializer.Serialize(before, Json),
                NewValuesJson = JsonSerializer.Serialize(new { entityName = incident.Title, incident.Status, incident.StatusReason, incident.ClosedAt, incident.MitigatedAt,
                    CancelledTaskIds = cancelled }, Json),
                Reason = reason, CreatedAt = now, ResultStatus = "SUCCESS"
            }, ct);
            return View(incident) with { CancelledTaskIds = cancelled.ToArray() };
        }, ct);
    }

    /// <summary>
    /// BR-60: a dismissed Incident cancels its unresolved corrective Tasks (OFFERED, ACCEPTED, IN_PROGRESS — including
    /// rework — and SUBMITTED) and withdraws their pending offers, in the dismissal transaction. VERIFIED and CANCELLED
    /// Tasks, offers, assignment history and evidence stay as they are for audit.
    /// </summary>
    private async Task<List<Guid>> CancelUnresolvedTasks(Incident incident, string reason, DateTime now, CancellationToken ct)
    {
        const string endReason = "INCIDENT_DISMISSED";
        var notifier = new TaskNotifier(store, clock);
        var cancelled = new List<Guid>();
        var tasks = await store.List<WorkTask>(t => t.IncidentId == incident.IncidentId
            && t.Status != WorkTaskStatus.Verified && t.Status != WorkTaskStatus.Cancelled, ct);
        foreach (var task in tasks)
        {
            var offerRecipients = new List<Guid>();
            foreach (var offer in await store.List<TaskOffer>(o => o.TaskId == task.TaskId && o.Status == TaskOfferStatus.Pending, ct))
            {
                offer.Status = TaskOfferStatus.Cancelled; offer.RespondedAt = now; offer.DeclineReasonCode = endReason;
                await store.Update(offer, ct);
                offerRecipients.Add(offer.StaffUserId);
            }
            foreach (var assignment in await store.List<TaskAssignmentHistory>(a => a.TaskId == task.TaskId && a.EndedAt == null, ct))
            {
                if (assignment.Status == OfferStatus.Pending) { assignment.Status = OfferStatus.Cancelled; assignment.RespondedAt = now; }
                assignment.EndedAt = now;
                assignment.Reason ??= endReason;
                await store.Update(assignment, ct);
            }
            var assignee = task.CurrentAssigneeUserId;
            var wasSubmitted = task.Status == WorkTaskStatus.Submitted;
            task.Status = WorkTaskStatus.Cancelled;
            await store.Update(task, ct);
            cancelled.Add(task.TaskId);
            var recipients = offerRecipients.Where(id => id != assignee).Distinct().ToList();
            if (recipients.Count > 0)
                await notifier.Send(TaskNotifier.OfferWithdrawn, "No longer needed", $"{task.Title}: the Incident was dismissed.", task, recipients, "OFFER_RECIPIENT", ct);
            if (assignee is { } staff)
                await notifier.Send(TaskNotifier.Cancelled, "Task cancelled",
                    wasSubmitted ? $"{task.Title}: the Incident was dismissed ({reason}). No verification is needed."
                                 : $"{task.Title}: the Incident was dismissed ({reason}). Stop work on this task.",
                    task, [staff], "ASSIGNEE", ct);
        }
        return cancelled;
    }

    private static object State(Incident incident) => new
    {
        incident.Status, incident.StatusReason, incident.ClosedAt, incident.MitigatedAt
    };

    private static IncidentActionView View(Incident incident) => new(incident.IncidentId, incident.Status,
        incident.StatusReason, incident.ClosedAt, incident.MitigatedAt, incident.UpdatedAt);
}
