using Supermarket.Domain;

namespace Supermarket.Application;

/// <summary>Read Event snapshots through the Staff member's Task or live offer, never through a public storage URL.</summary>
public sealed class TaskDetectionEvidence(ISetupStore store, ICurrentUser current, IClock clock, ITaskEvidenceStorage files)
{
    public async Task<EvidenceFile> ForTask(Guid taskId, string priority, CancellationToken ct)
    {
        var task = UseCase.Found(await store.Find<WorkTask>(taskId, ct));
        if (current.Role == "STAFF")
        {
            if (task.CurrentAssigneeUserId != current.UserId) throw Missing();
        }
        else UseCase.Viewer(current);
        return await Open(task, priority, ct);
    }

    public async Task<EvidenceFile> ForOffer(Guid offerId, string priority, CancellationToken ct)
    {
        UseCase.Staff(current);
        var offer = await store.Find<TaskOffer>(offerId, ct);
        if (offer is null || offer.StaffUserId != current.UserId) throw Missing();
        var task = UseCase.Found(await store.Find<WorkTask>(offer.TaskId, ct));
        var assigned = task.CurrentAssigneeUserId == current.UserId;
        var open = offer.Status == TaskOfferStatus.Pending && offer.ExpiresAt > clock.UtcNow
            && (task.Status == WorkTaskStatus.Offered && task.CurrentAssigneeUserId is null
                || offer.DispatchScope == TaskDispatchScope.Manual && task.Status == WorkTaskStatus.Accepted);
        if (!assigned && !open) throw Missing();
        return await Open(task, priority, ct);
    }

    private async Task<EvidenceFile> Open(WorkTask task, string priority, CancellationToken ct)
    {
        if (task.OriginType != TaskOrigin.OperationalEvent || task.EventId is not { } eventId) throw Missing();
        var source = await store.Find<OperationalEvent>(eventId, ct);
        var frame = OperationalEventEvidence.Read(source?.MetadataJson).SingleOrDefault(item => item.Priority == priority);
        if (frame is null) throw Missing();
        return await files.Open(eventId, frame.Token, ct) ?? throw Missing();
    }

    private static ApplicationException Missing() => new("NOT_FOUND", "Detection evidence is unavailable.", 404);
}
