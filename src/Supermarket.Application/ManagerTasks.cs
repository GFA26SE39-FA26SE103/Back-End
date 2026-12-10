using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record ManagerTaskAssignmentView(Guid AssignmentId, string? StaffName, string AssignmentType,
    string Status, DateTime AssignedAt, DateTime? RespondedAt, DateTime? EndedAt, string? Reason);
public sealed record ManagerTaskView(StaffTaskView Task, Guid? EventId, Guid? IncidentId, DateTime? VerifiedAt,
    DateTime AsOf, ManagerTaskAssignmentView[] AssignmentHistory);
public sealed record ManagerTaskListItem(StaffTaskView Task, DateTime? VerifiedAt);
public sealed record ManagerTaskZone(Guid ZoneId, string Name);
public sealed record ManagerTaskPage(ManagerTaskListItem[] Items, int Total, int Page, int PageSize, DateTime AsOf, ManagerTaskZone[] Zones);

/// <summary>Manager oversight only. Assignment, Staff execution and Operator verification remain separate use cases.</summary>
public sealed class ManagerTasks(ISetupStore store, ICurrentUser current, IClock clock, ITaskSchema schema, TaskViews views)
{
    public async Task<ManagerTaskPage> List(string? status, Guid? zoneId, string? search, int page, int pageSize, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        if (page is < 1 or > 100000 || pageSize is < 1 or > 100)
            throw new ApplicationException("INVALID_PAGE", "Choose a valid page and page size (1–100).", 400);
        Rules.Optional(search, 200, "Search");
        var selected = string.IsNullOrWhiteSpace(status) ? "ACTIVE" : status.Trim().ToUpperInvariant();
        Rules.Status(selected, "ACTIVE", "ALL", WorkTaskStatus.Offered, WorkTaskStatus.Accepted, WorkTaskStatus.InProgress,
            WorkTaskStatus.Submitted, WorkTaskStatus.Verified, WorkTaskStatus.Cancelled);
        var statuses = selected == "ALL" ? new[] { WorkTaskStatus.Offered, WorkTaskStatus.Accepted, WorkTaskStatus.InProgress,
                WorkTaskStatus.Submitted, WorkTaskStatus.Verified, WorkTaskStatus.Cancelled }
            : selected == "ACTIVE" ? new[] { WorkTaskStatus.Offered, WorkTaskStatus.Accepted, WorkTaskStatus.InProgress, WorkTaskStatus.Submitted }
            : [selected];
        var markets = await store.List<Domain.Supermarket>(ct: ct);
        if (markets.Count != 1) throw new ApplicationException("NOT_FOUND", "The configured store was not found.", 404);
        var marketId = markets[0].SupermarketId;
        var floorIds = (await store.List<Floor>(floor => floor.SupermarketId == marketId, ct)).Select(floor => floor.FloorId).ToList();
        var zones = (await store.List<Zone>(zone => floorIds.Contains(zone.FloorId), ct)).OrderBy(zone => zone.Name).ToArray();
        if (zoneId is not null && !zones.Any(zone => zone.ZoneId == zoneId))
            throw new ApplicationException("NOT_FOUND", "The selected zone was not found.", 404);
        var zoneIds = zones.Where(zone => zoneId == null || zone.ZoneId == zoneId).Select(zone => zone.ZoneId).ToList();
        var rows = await store.List<WorkTask>(task => zoneIds.Contains(task.ZoneId) && statuses.Contains(task.Status), ct);
        var query = search?.Trim();
        var filtered = rows.Where(task => string.IsNullOrEmpty(query) || task.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(task => task.CreatedAt).ThenBy(task => task.TaskId).ToArray();
        var batch = filtered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        var verified = batch.ToDictionary(task => task.TaskId, task => Utc(task.VerifiedAt));
        var items = (await views.Tasks(batch, ct)).Select(task => new ManagerTaskListItem(task, verified[task.TaskId])).ToArray();
        return new(items, filtered.Length, page, pageSize, Utc(clock.UtcNow)!.Value,
            zones.Select(zone => new ManagerTaskZone(zone.ZoneId, zone.Name)).ToArray());
    }

    public async Task<ManagerTaskView> Get(Guid taskId, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        var task = UseCase.Found(await store.Find<WorkTask>(taskId, ct));
        var zone = UseCase.Found(await store.Find<Zone>(task.ZoneId, ct));
        var floor = UseCase.Found(await store.Find<Floor>(zone.FloorId, ct));
        var markets = await store.List<Domain.Supermarket>(ct: ct);
        if (markets.Count != 1 || markets[0].SupermarketId != floor.SupermarketId)
            throw new ApplicationException("NOT_FOUND", "The task was not found.", 404);

        var assignments = await store.List<TaskAssignmentHistory>(row => row.TaskId == taskId, ct);
        var staffIds = assignments.Select(row => row.StaffUserId).Distinct().ToList();
        var names = (await store.List<UserAccount>(row => staffIds.Contains(row.UserId), ct)).ToDictionary(row => row.UserId, row => row.FullName);
        var history = assignments.OrderBy(row => row.AssignedAt).ThenBy(row => row.TaskAssignmentId)
            .Select(row => new ManagerTaskAssignmentView(row.TaskAssignmentId, names.GetValueOrDefault(row.StaffUserId),
                row.AssignmentType, row.Status, Utc(row.AssignedAt)!.Value, Utc(row.RespondedAt), Utc(row.EndedAt), row.Reason)).ToArray();
        return new((await views.Tasks([task], ct)).Single(), task.EventId, task.IncidentId, Utc(task.VerifiedAt), Utc(clock.UtcNow)!.Value, history);
    }

    private static DateTime? Utc(DateTime? value) => value is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;
}
