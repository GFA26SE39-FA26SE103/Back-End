using Supermarket.Domain;
namespace Supermarket.Application;

public interface IOperatorTaskQueries
{
    Task<Guid[]> NeedingAssignmentIds(int limit, CancellationToken ct);
}

public sealed record ManualTaskRequest(Guid TaskId, Guid ZoneId, string TaskTypeCode, string Title, string? Instructions);
public sealed record ManualTaskZone(Guid ZoneId, string Name, string FloorName);
public sealed record ManualTaskType(string Code, string Name, string PriorityCode, int ResponseTargetSec, int ResolutionTargetSec);
public sealed record ManualTaskOptions(ManualTaskZone[] Zones, ManualTaskType[] TaskTypes);

/// <summary>Operator task board and manual assignment after escalation (BR-20, BR-22). Staff must accept a manual offer.</summary>
public sealed class OperatorTasks(ISetupStore store, ICurrentUser current, IClock clock, StaffRoster roster, TaskDispatch dispatch, TaskNotifier notifier, TaskViews views,
    ITaskSchema schema, IOperatorTaskQueries queries, StandaloneTaskSlaPolicyService taskSla)
{
    private const int ResultLimit = 200;
    private static readonly string[] ManualCodes = Enumerable.Range(1, 11).Select(number => $"TT-{number:00}").ToArray();

    public async Task<ManualTaskOptions> ManualOptions(CancellationToken ct)
    {
        UseCase.Operator(current);
        await schema.Require(ct);
        if (await store.Count<Zone>(z => z.Status == "ACTIVE", ct) > 500)
            throw new ApplicationException("ZONE_RESULTS_LIMIT", "Too many active zones for manual task creation.", 422);
        var zones = await store.List<Zone>(z => z.Status == "ACTIVE", ct);
        var floorIds = zones.Select(z => z.FloorId).Distinct().ToArray();
        var floors = await store.List<Floor>(f => floorIds.Contains(f.FloorId), ct);
        var choices = from zone in zones
                      join floor in floors on zone.FloorId equals floor.FloorId
                      orderby floor.FloorNumber, zone.Name
                      select new ManualTaskZone(zone.ZoneId, zone.Name, floor.Name);

        var types = await store.List<TaskType>(t => t.Status == "ACTIVE" && (ManualCodes.Contains(t.Code) || t.SourceCategory == TaskTypeCatalog.ManualCategory), ct);
        var ids = types.Select(t => t.TaskTypeId).ToArray();
        var policies = await store.List<SlaPolicy>(p => p.IsEnabled && p.ProblemDomain == SlaPolicyRules.StandaloneTaskDomain
            && p.TaskTypeId != null && ids.Contains(p.TaskTypeId.Value), ct);
        var byType = policies.ToLookup(p => p.TaskTypeId);
        var available = new List<ManualTaskType>();
        foreach (var group in types.GroupBy(t => t.Code).OrderBy(g => g.Key))
        {
            if (group.Count() != 1) continue;
            var type = group.Single();
            var matches = byType[type.TaskTypeId];
            if (type.RequiredSpecialtyId == Guid.Empty || matches.Count() != 1) continue;
            var policy = matches.Single();
            if (StandaloneTaskSlaPolicyService.IsValid(policy, type.TaskTypeId))
                available.Add(new(type.Code, type.Name, policy.PriorityCode, policy.ResponseTargetSec, policy.ResolutionTargetSec));
        }
        return new(choices.ToArray(), available.ToArray());
    }

    public async Task<StaffTaskView> CreateManual(ManualTaskRequest request, CancellationToken ct)
    {
        UseCase.Operator(current);
        await schema.Require(ct);
        if (request.TaskId == Guid.Empty || request.ZoneId == Guid.Empty)
            throw new ApplicationException("TASK_SOURCE_REQUIRED", "Provide Task and Zone IDs.", 422);
        var title = Rules.Text(request.Title, 200, "Title").Trim();
        Rules.Optional(request.Instructions, 4000, "Instructions");
        var code = Rules.Text(request.TaskTypeCode, 50, "Task type code").Trim().ToUpperInvariant();
        var types = await store.List<TaskType>(item => item.Code == code, ct);
        if (types.Count != 1) throw new ApplicationException("MANUAL_TASK_TYPE_INVALID", "Task type is missing or ambiguous.", 422);
        var type = types[0];
        var zone = UseCase.Found(await store.Find<Zone>(request.ZoneId, ct));
        if (zone.Status != "ACTIVE") throw new ApplicationException("ZONE_INACTIVE", "The selected Zone is inactive.", 422);
        var task = await store.Transaction(async () =>
        {
            var existing = await store.Find<WorkTask>(request.TaskId, ct);
            if (existing is not null)
            {
                if (existing.OriginType != TaskOrigin.Manual || existing.ZoneId != request.ZoneId || existing.TaskTypeId != type.TaskTypeId
                    || existing.Title != title || existing.Description != request.Instructions?.Trim())
                    throw new ApplicationException("TASK_ID_CONFLICT", "This Task ID was used for different content.", 409);
                return existing;
            }
            var active = UseCase.Found(await store.Find<TaskType>(type.TaskTypeId, ct));
            if (active.Status != "ACTIVE" || (!ManualCodes.Contains(code) && active.SourceCategory != TaskTypeCatalog.ManualCategory))
                throw new ApplicationException("MANUAL_TASK_TYPE_INVALID", "Select an active standalone Task type.", 422);
            var created = new WorkTask { TaskId = request.TaskId, ZoneId = request.ZoneId, OriginType = TaskOrigin.Manual,
                TaskTypeId = type.TaskTypeId, Title = title, Description = request.Instructions?.Trim(), Status = WorkTaskStatus.Offered };
            await taskSla.Apply(created, ct);
            TaskVerificationRules.Initialize(created, active, created.Priority);
            await store.Add(created, ct);
            await notifier.NotifyCreated(created, zone.Name, ct);
            await dispatch.OfferStandaloneTask(created, ct);
            return created;
        }, ct);
        return (await views.Tasks([task], ct)).Single();
    }

    public async Task<TaskOfferView[]> Offers(string? status, Guid? taskId, CancellationToken ct)
    {
        UseCase.Operator(current);
        await schema.Require(ct);
        var statuses = status is null ? new[] { TaskOfferStatus.Pending, TaskOfferStatus.Accepted, TaskOfferStatus.Declined, TaskOfferStatus.Expired, TaskOfferStatus.Cancelled }
            : status.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var value in statuses) Rules.Status(value, TaskOfferStatus.Pending, TaskOfferStatus.Accepted, TaskOfferStatus.Declined, TaskOfferStatus.Expired, TaskOfferStatus.Cancelled);
        var rows = await store.List<TaskOffer>(o => statuses.Contains(o.Status) && (taskId == null || o.TaskId == taskId), ct);
        return await views.Offers(rows.OrderByDescending(o => o.OfferedAt).Take(ResultLimit).ToList(), ct);
    }

    public async Task<TaskOfferView> Offer(Guid offerId, CancellationToken ct)
    {
        UseCase.Operator(current);
        await schema.Require(ct);
        var offer = UseCase.Found(await store.Find<TaskOffer>(offerId, ct));
        return (await views.Offers([offer], ct)).Single();
    }

    public async Task<StaffTaskView[]> List(string? status, bool needsAssignment, CancellationToken ct)
    {
        UseCase.Viewer(current);
        await schema.Require(ct);
        var statuses = status is null ? [WorkTaskStatus.Offered, WorkTaskStatus.Accepted, WorkTaskStatus.InProgress, WorkTaskStatus.Submitted]
            : status.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var s in statuses) Rules.Status(s, WorkTaskStatus.Offered, WorkTaskStatus.Accepted, WorkTaskStatus.InProgress, WorkTaskStatus.Submitted, WorkTaskStatus.Verified, WorkTaskStatus.Cancelled);
        if (!needsAssignment)
        {
            var tasks = await store.List<WorkTask>(t => statuses.Contains(t.Status), ct);
            return await views.Tasks(tasks.OrderByDescending(t => t.CreatedAt).Take(ResultLimit).ToList(), ct);
        }

        if (!statuses.Contains(WorkTaskStatus.Offered)) return [];
        var ids = await queries.NeedingAssignmentIds(ResultLimit, ct);
        if (ids.Length == 0) return [];
        var byId = (await store.List<WorkTask>(t => ids.Contains(t.TaskId), ct)).ToDictionary(t => t.TaskId);
        return await views.Tasks(ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList(), ct);
    }

    public async Task<StaffTaskView> Get(Guid taskId, CancellationToken ct)
    {
        await schema.Require(ct);
        var task = UseCase.Found(await store.Find<WorkTask>(taskId, ct));
        if (current.Role == "STAFF")
        {
            var me = current.UserId;
            var involved = task.CurrentAssigneeUserId == me
                || (await store.List<TaskOffer>(o => o.TaskId == taskId && o.StaffUserId == me, ct)).Count > 0
                || (await store.List<TaskAssignmentHistory>(a => a.TaskId == taskId && a.StaffUserId == me, ct)).Count > 0;
            if (!involved) throw new ApplicationException("NOT_FOUND", "The resource was not found.", 404);
        }
        else UseCase.Viewer(current);
        return (await views.Tasks([task], ct)).Single();
    }

    public async Task<AssignableStaffView[]> AssignableStaff(Guid taskId, CancellationToken ct)
    {
        UseCase.Operator(current);
        await schema.Require(ct);
        var task = UseCase.Found(await store.Find<WorkTask>(taskId, ct));
        var excluded = await RejectedPerformers(taskId, ct);
        var onShift = await roster.OnShift(clock.UtcNow, ct);
        var type = task.TaskTypeId is { } taskTypeId ? await store.Find<TaskType>(taskTypeId, ct) : null;
        // Historical/manual tasks may predate V7 TaskType data. Enforce specialty whenever
        // the task is typed; keep those legacy tasks manually assignable for migration safety.
        return onShift.Where(s => (type is null || TaskTypeSpecialtyRules.Allows(type, s.User.SpecialtyId))
                && s.ActiveTasks < TaskRules.MaxActiveTasks && !excluded.Contains(s.User.UserId))
            .Select(s => new AssignableStaffView(s.User.UserId, s.User.FullName, s.ZoneIds.Contains(task.ZoneId), s.ActiveTasks, s.EndsAt))
            .OrderByDescending(s => s.AssignedToZone).ThenBy(s => s.ActiveTasks).ThenBy(s => s.FullName).ToArray();
    }

    public async Task<StaffTaskView> Assign(Guid taskId, TaskAssignRequest request, CancellationToken ct)
    {
        UseCase.Operator(current);
        await schema.Require(ct);
        Rules.Optional(request.Reason, 2000, "Reason");
        await store.Transaction(async () =>
        {
            var task = UseCase.Found(await store.Find<WorkTask>(taskId, ct));
            if (request.ExpectedUpdatedAt is { } expected && expected != task.UpdatedAt)
                throw new ApplicationException("TASK_CHANGED", "This task changed. Reload its current assignment before assigning again.");
            if (task.Status is not (WorkTaskStatus.Offered or WorkTaskStatus.Accepted))
                throw new ApplicationException("TASK_NOT_ASSIGNABLE", "Only an offered task, or an accepted task that has not started, can be assigned.");
            var now = clock.UtcNow;
            var staff = (await roster.OnShift(now, ct)).SingleOrDefault(s => s.User.UserId == request.StaffUserId)
                ?? throw new ApplicationException("STAFF_NOT_ON_SHIFT", "The Staff member is not checked in to a current shift.");
            if (task.CurrentAssigneeUserId == staff.User.UserId) return 0;
            if ((await RejectedPerformers(taskId, ct)).Contains(staff.User.UserId))
                throw new ApplicationException("STAFF_REJECTED_TWICE", "This Staff member's rejected work requires assigning a different Staff member.");
            if (staff.ActiveTasks >= TaskRules.MaxActiveTasks) throw new ApplicationException("WORKLOAD_LIMIT", "The Staff member has reached the active-task limit.");
            if (task.TaskTypeId is not null && !await roster.HasRequiredSpecialty(task, staff.User, ct))
                throw new ApplicationException("SPECIALTY_MISMATCH", "The Staff member's specialty does not match this TaskType.", 422);
            if (task.CurrentAssigneeUserId is not null || !staff.ZoneIds.Contains(task.ZoneId))
                Rules.Require(!string.IsNullOrWhiteSpace(request.Reason), "REASON_REQUIRED", "A reason is required for reassignment or assignment outside the Task Zone.");
            await dispatch.CloseOpenOffers(taskId, TaskOfferStatus.Cancelled, "MANUALLY_ASSIGNED", now, ct);
            var offer = new TaskOffer
            {
                OfferId = Guid.NewGuid(), TaskId = taskId, StaffUserId = staff.User.UserId, DispatchCycleId = Guid.NewGuid(),
                WaveNumber = 1, DispatchScope = TaskDispatchScope.Manual, Status = TaskOfferStatus.Pending,
                OfferedAt = now, ExpiresAt = now.AddSeconds(await dispatch.OfferTimeout(task, ct))
            };
            await store.Add(offer, ct);
            await store.Add(new TaskAssignmentHistory { TaskAssignmentId = Guid.NewGuid(), TaskId = taskId, StaffUserId = staff.User.UserId, AssignedByUserId = current.UserId,
                AssignmentType = TaskAssignmentType.Manual, Status = OfferStatus.Pending, AssignedAt = now, Reason = request.Reason?.Trim() }, ct);
            // The proposal is part of the Task's assignment state; bump its concurrency version so
            // another Operator cannot replace it using the stale board snapshot.
            await store.Update(task, ct);
            await notifier.Send(TaskNotifier.Offer, $"{task.Priority} · Task assignment request", task.Title, task, [staff.User.UserId], "MANUAL_ASSIGNEE", ct);
            return 0;
        }, ct);
        return (await views.Tasks([UseCase.Found(await store.Find<WorkTask>(taskId, ct))], ct)).Single();
    }

    /// <summary>Staff excluded after either two initial rejections or a rejected replacement submission.</summary>
    private async Task<HashSet<Guid>> RejectedPerformers(Guid taskId, CancellationToken ct)
        => (await store.List<TaskAssignmentHistory>(a => a.TaskId == taskId
            && TaskEvidenceRules.ReassignmentExclusionReasons.Contains(a.Reason!), ct)).Select(a => a.StaffUserId).ToHashSet();
}
