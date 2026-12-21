using Supermarket.Domain;
using Store = Supermarket.Domain.Supermarket;
namespace Supermarket.Application;

/// <summary>
/// Manager shift planning (MF-04, BR-02/33/34/35): weekly Work Shifts, DRAFT assignments of active Staff to a shift and one Zone,
/// publishing a date range (blocked while any active Zone has fewer than one Staff member), edits and cancellation before the 24-hour cutoff,
/// and Staff leave (StaffUnavailability). Staff only see SCHEDULED (published) assignments.
/// </summary>
public sealed partial class ShiftPlanning(ISetupStore store, ICurrentUser current, IClock clock, StoreCalendar calendar, SwapPlanner planner, TaskNotifier notifier, IShiftSwapSchema schema)
{
    public const string Published = "SHIFT_PUBLISHED", Changed = "SHIFT_CHANGED", Removed = "SHIFT_CANCELLED";
    private const string DuplicateWorkShiftTime = "DUPLICATE_WORK_SHIFT_TIME";

    /// <summary>Compatibility setter for the fixed one-Staff minimum in each active Zone/Shift.</summary>
    public Task<ZoneView> SetZoneMinimumStaff(Guid zoneId, ZoneMinimumStaffRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        Rules.MinimumStaff(request.MinStaff);
        return store.Transaction(async () =>
        {
            var zone = UseCase.Found(await store.Find<Zone>(zoneId, ct));
            if (request.ExpectedUpdatedAt is { } expected && expected != zone.UpdatedAt)
                throw new ApplicationException("ZONE_CHANGED", "Zone staffing changed; reload before saving.");
            zone.MinStaff = request.MinStaff;
            await store.Update(zone, ct);
            return StoreSetup.View(zone);
        }, ct);
    }

    public async Task<WorkShiftView[]> WorkShifts(DateOnly? weekStart, CancellationToken ct)
    {
        UseCase.Viewer(current);
        await schema.Require(ct);
        var week = weekStart ?? ShiftRules.WeekStart(calendar.Today(clock.UtcNow));
        ShiftRules.Monday(week);
        var shifts = await store.List<Shift>(s => s.WeekStart == week, ct);
        var live = (await store.List<ShiftAssignment>(a => a.Status != ShiftAssignmentStatus.Cancelled, ct)).Select(a => a.ShiftId).ToHashSet();
        if (await store.StaffingReady(ct))
            live.UnionWith((await store.List<StaffingRequirement>(r => r.Status == "APPROVED"
                && r.WorkDate >= week && r.WorkDate <= week.AddDays(6), ct)).Select(r => r.ShiftId));
        return shifts.OrderBy(s => s.StartTime).ThenBy(s => s.Name).Select(s => WorkShift(s, live.Contains(s.ShiftId))).ToArray();
    }

    public async Task<WorkShiftView> CreateWorkShift(CreateWorkShiftRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        ShiftRules.Monday(request.WeekStart);
        var name = ShiftRules.WorkShift(request.Name, request.StartTime, request.EndTime);
        var start = StoredShiftTime(request.StartTime);
        var end = StoredShiftTime(request.EndTime);
        ShiftRules.WorkShift(name, start, end);
        var shift = await store.Transaction(async () =>
        {
            var market = (await store.List<Store>(null, ct)).OrderBy(s => s.CreatedAt).FirstOrDefault()
                ?? throw new ApplicationException("SUPERMARKET_REQUIRED", "Create the supermarket before Work Shifts.", 422);
            UseCase.Unique((await store.List<Shift>(s => s.SupermarketId == market.SupermarketId && s.WeekStart == request.WeekStart && s.Name == name, ct)).Count > 0);
            await RequireAvailableWorkShiftTime(market.SupermarketId, request.WeekStart, start, end, null, ct);
            var row = new Shift { ShiftId = Guid.NewGuid(), SupermarketId = market.SupermarketId, Name = name, StartTime = start, EndTime = end,
                WeekStart = request.WeekStart, Status = WorkShiftStatus.Active };
            await store.Add(row, ct);
            return row;
        }, ct);
        return WorkShift(UseCase.Found(await store.Find<Shift>(shift.ShiftId, ct)), false);
    }

    public async Task<WorkShiftView[]> CopyWorkShiftWeek(CopyWorkShiftWeekRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        ShiftRules.Monday(request.SourceWeekStart); ShiftRules.Monday(request.TargetWeekStart);
        Rules.Require(request.SourceWeekStart != request.TargetWeekStart, "INVALID_WEEK_RANGE", "Source and target weeks must be different.");
        await store.Transaction(async () =>
        {
            var source = await store.List<Shift>(s => s.WeekStart == request.SourceWeekStart && s.Status == WorkShiftStatus.Active, ct);
            if (source.Count == 0) throw new ApplicationException("SOURCE_WEEK_EMPTY", "The source week has no active Work Shifts to copy.", 422);
            if ((await store.List<Shift>(s => s.WeekStart == request.TargetWeekStart, ct)).Count > 0)
                throw new ApplicationException("TARGET_WEEK_NOT_EMPTY", "The target week already has Work Shifts.");
            foreach (var shift in source)
            {
                ShiftRules.WorkShift(shift.Name, shift.StartTime, shift.EndTime);
                if (source.Any(other => other.ShiftId != shift.ShiftId && other.SupermarketId == shift.SupermarketId
                    && ShiftRules.Overlaps(shift.StartTime, shift.EndTime, other.StartTime, other.EndTime)))
                    throw new ApplicationException("OVERLAPPING_WORK_SHIFT_TIME", "The source week contains overlapping active Work Shifts. Correct them before copying.");
            }
            foreach (var shift in source)
                await store.Add(new Shift { ShiftId = Guid.NewGuid(), SupermarketId = shift.SupermarketId, WeekStart = request.TargetWeekStart,
                    Name = shift.Name, StartTime = shift.StartTime, EndTime = shift.EndTime, Status = WorkShiftStatus.Active }, ct);
            return 0;
        }, ct);
        return await WorkShifts(request.TargetWeekStart, ct);
    }

    public async Task<WorkShiftView> UpdateWorkShift(Guid id, UpdateWorkShiftRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        if (request.Status is not null) Rules.Status(request.Status, WorkShiftStatus.Active, WorkShiftStatus.Inactive);
        var inUse = await store.Transaction(async () =>
        {
            var shift = UseCase.Found(await store.Find<Shift>(id, ct));
            var used = (await store.List<ShiftAssignment>(a => a.ShiftId == id && a.Status != ShiftAssignmentStatus.Cancelled, ct)).Count > 0;
            if (!used && await store.StaffingReady(ct))
                used = await store.Count<StaffingRequirement>(r => r.ShiftId == id && r.Status == "APPROVED", ct) > 0;
            var requestedStart = request.StartTime ?? shift.StartTime;
            var requestedEnd = request.EndTime ?? shift.EndTime;
            var start = StoredShiftTime(requestedStart);
            var end = StoredShiftTime(requestedEnd);
            if (used && (start != shift.StartTime || end != shift.EndTime))
                throw new ApplicationException("SHIFT_IN_USE", "Work Shift times cannot change after assignments use it in this week.");
            var status = request.Status ?? shift.Status;
            var name = status == WorkShiftStatus.Active
                ? ShiftRules.WorkShift(request.Name ?? shift.Name, start, end)
                : Rules.Text(request.Name ?? shift.Name, 200, "Shift name");
            UseCase.Unique((await store.List<Shift>(s => s.SupermarketId == shift.SupermarketId && s.WeekStart == shift.WeekStart && s.Name == name && s.ShiftId != id, ct)).Count > 0);
            if (status == WorkShiftStatus.Active)
                await RequireAvailableWorkShiftTime(shift.SupermarketId, shift.WeekStart, start, end, id, ct);
            shift.Name = name; shift.StartTime = start; shift.EndTime = end; shift.Status = status;
            await store.Update(shift, ct);
            return used;
        }, ct);
        return WorkShift(UseCase.Found(await store.Find<Shift>(id, ct)), inUse);
    }

    private async Task RequireAvailableWorkShiftTime(Guid supermarketId, DateOnly weekStart, TimeOnly start, TimeOnly end,
        Guid? exceptShiftId, CancellationToken ct)
    {
        var matches = await store.List<Shift>(shift => shift.SupermarketId == supermarketId && shift.WeekStart == weekStart
            && shift.Status == WorkShiftStatus.Active
            && (exceptShiftId == null || shift.ShiftId != exceptShiftId), ct);
        if (matches.OrderBy(shift => shift.Name, StringComparer.Ordinal)
            .FirstOrDefault(shift => ShiftRules.Overlaps(start, end, shift.StartTime, shift.EndTime)) is { } match)
            throw new ApplicationException(match.StartTime == start && match.EndTime == end ? DuplicateWorkShiftTime : "OVERLAPPING_WORK_SHIFT_TIME",
                $"The proposed hours overlap active Work Shift \"{match.Name}\" ({match.StartTime:HH:mm}–{match.EndTime:HH:mm}). Choose non-overlapping hours.");
    }

    private static TimeOnly StoredShiftTime(TimeOnly time)
    {
        // Compare and save at the whole-second precision of the Shift table.
        var rounded = time.Add(TimeSpan.FromMilliseconds(500));
        return new TimeOnly(rounded.Hour, rounded.Minute, rounded.Second);
    }

    /// <summary>Assignments and BR-02 coverage for a date range; defaults to the current local Monday–Sunday week.</summary>
    public async Task<ScheduleView> Schedule(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        UseCase.Viewer(current);
        await schema.Require(ct);
        var today = calendar.Today(clock.UtcNow);
        var start = from ?? today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var end = to ?? start.AddDays(6);
        ShiftRules.Range(start, end);
        var context = await planner.Load(start, end, ct);
        var rows = context.Assignments.Where(a => a.WorkDate >= start && a.WorkDate <= end).ToList();
        var userIds = rows.Select(a => a.UserId).Distinct().ToList();
        var names = (await store.List<UserAccount>(u => userIds.Contains(u.UserId), ct)).ToDictionary(u => u.UserId, u => u.FullName);
        var zones = await ActiveZones(context, ct);
        var cashierIds = await CashierSpecialties(ct);
        var now = clock.UtcNow;
        var pending = context.Pending.Where(r => r.ExpiresAt is null || r.ExpiresAt > now).ToList();
        var views = rows.Select(a => planner.Slot(context, a)).OfType<SwapSlot>().OrderBy(s => s.StartsAt).ThenBy(s => names.GetValueOrDefault(s.Assignment.UserId))
            .Select(s => new ScheduledShiftView(s.Assignment.ShiftAssignmentId, s.Assignment.UserId, names.GetValueOrDefault(s.Assignment.UserId) ?? "", s.Shift.ShiftId, s.Shift.Name,
                s.Assignment.WorkDate, s.StartsAt, s.EndsAt, s.Assignment.Status, s.Assignment.CheckInAt,
                SwapPlanner.ZoneIds(context, s.Assignment.ShiftAssignmentId).Where(zones.ContainsKey).Select(z => new ShiftZoneView(z, zones[z].Name)).ToArray(),
                Editable(s, now),
                pending.FirstOrDefault(r => r.RequesterShiftAssignmentId == s.Assignment.ShiftAssignmentId || r.TargetShiftAssignmentId == s.Assignment.ShiftAssignmentId)?.SwapRequestId,
                s.Assignment.UpdatedAt, context.Staff.GetValueOrDefault(s.Assignment.UserId)?.SpecialtyId is { } id && cashierIds.Contains(id)))
            .ToArray();
        var coverage = Coverage(context, zones, start, end);
        return new(start, end, views, coverage, rows.Count(a => a.Status == ShiftAssignmentStatus.Draft), coverage.Count(c => c.BelowMinimum), await StaffingViews(context, start, end, ct));
    }

    /// <summary>Lists assignment options, applying direct COVER rules when replacing a published assignment.</summary>
    public async Task<StaffOptionView[]> StaffOptions(Guid shiftId, DateOnly workDate, Guid? replacingAssignmentId, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        var context = await planner.Load(workDate, workDate, ct);
        var shift = context.Shifts.GetValueOrDefault(shiftId) ?? throw new ApplicationException("NOT_FOUND", "The resource was not found.", 404);
        RequireWorkShiftWeek(shift, workDate);
        if (shift.Status != WorkShiftStatus.Active) throw new ApplicationException("SHIFT_INACTIVE", "Activate the Work Shift before assigning Staff.");
        ShiftRules.WorkShift(shift.Name, shift.StartTime, shift.EndTime);
        await RequireAvailableWorkShiftTime(shift.SupermarketId, shift.WeekStart, shift.StartTime, shift.EndTime, shift.ShiftId, ct);
        var published = context.Assignments.Find(a => a.ShiftAssignmentId == replacingAssignmentId
            && a.ShiftId == shiftId && a.WorkDate == workDate && a.Status == ShiftAssignmentStatus.Scheduled);
        var slot = planner.Slot(context, published ?? new ShiftAssignment
        {
            ShiftAssignmentId = replacingAssignmentId ?? Guid.NewGuid(), ShiftId = shiftId, WorkDate = workDate
        })!;
        var now = clock.UtcNow;
        RequireNotice(slot, now);
        var specialties = (await store.List<StaffSpecialty>(ct: ct)).ToDictionary(specialty => specialty.SpecialtyId);
        return context.Staff.Values.Select(user =>
        {
            var specialty = user.SpecialtyId is { } id ? specialties.GetValueOrDefault(id) : null;
            var checks = published is null
                ? planner.PersonChecks(context, user.FullName, user.UserId, slot, null)
                : planner.Checks(context, new(SwapType.Cover, published.UserId, slot, user.UserId, null), now,
                    enforceOneOpenRequest: false);
            var problems = checks.Where(c => !c.Passed).Select(c => c.Message).ToList();
            if (context.Assignments.Any(a => a.UserId == user.UserId && a.ShiftId == shiftId && a.WorkDate == workDate))
                problems.Insert(0, $"{user.FullName} is already on this shift.");
            return new StaffOptionView(user.UserId, user.FullName, problems.Count == 0,
                planner.WeeklyHours(context, user.UserId, slot, null), problems.ToArray(), specialty?.Name, specialty?.Code);
        }).OrderByDescending(o => o.Eligible).ThenBy(o => o.WeeklyHoursAfter).ThenBy(o => o.FullName).ToArray();
    }

    /// <summary>Adds a DRAFT assignment; Staff see it once the range is published.</summary>
    public async Task<ScheduledShiftView> Assign(AssignShiftRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        var zoneIds = ZoneList(request.ZoneIds);
        var id = await store.Transaction(async () =>
        {
            var context = await planner.Load(request.WorkDate, request.WorkDate, ct);
            var shift = context.Shifts.GetValueOrDefault(request.ShiftId) ?? throw new ApplicationException("NOT_FOUND", "The Work Shift was not found.", 404);
            RequireWorkShiftWeek(shift, request.WorkDate);
            if (shift.Status != WorkShiftStatus.Active) throw new ApplicationException("SHIFT_INACTIVE", "Activate the Work Shift before assigning Staff.");
            ShiftRules.WorkShift(shift.Name, shift.StartTime, shift.EndTime);
            await RequireAvailableWorkShiftTime(shift.SupermarketId, shift.WeekStart, shift.StartTime, shift.EndTime, shift.ShiftId, ct);
            var user = context.Staff.GetValueOrDefault(request.UserId) ?? throw new ApplicationException("NOT_STAFF", "Only active Staff accounts can be scheduled.", 422);
            await RequirePlacement(user, zoneIds, ct);
            var existing = (await store.List<ShiftAssignment>(a => a.UserId == request.UserId && a.ShiftId == request.ShiftId && a.WorkDate == request.WorkDate, ct)).SingleOrDefault();
            if (existing is not null && existing.Status != ShiftAssignmentStatus.Cancelled)
                throw new ApplicationException("ALREADY_ASSIGNED", $"{user.FullName} is already on this shift.");
            var row = existing ?? new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = request.UserId, ShiftId = request.ShiftId, WorkDate = request.WorkDate };
            var slot = planner.Slot(context, row)!;
            Future(slot);
            Allowed(planner.PersonChecks(context, user.FullName, user.UserId, slot, null));
            row.Status = ShiftAssignmentStatus.Draft; row.CheckInAt = null; row.CheckOutAt = null;
            // A cancelled row is reused because (user, shift, work date) is unique.
            if (existing is null) await store.Add(row, ct); else await store.Update(row, ct);
            await SetZones(row.ShiftAssignmentId, zoneIds, ct);
            return row.ShiftAssignmentId;
        }, ct);
        return await View(id, ct);
    }

    public async Task<ScheduledShiftView> Update(Guid id, UpdateAssignmentRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        var zoneIds = request.ZoneIds is null ? null : ZoneList(request.ZoneIds);
        await store.Transaction(async () =>
        {
            var row = UseCase.Found(await store.Find<ShiftAssignment>(id, ct));
            var context = await planner.Load(row.WorkDate, row.WorkDate, ct);
            var slot = UseCase.Found(planner.Slot(context, row));
            await Changeable(slot, ct);
            ShiftRules.WorkShift(slot.Shift.Name, slot.Shift.StartTime, slot.Shift.EndTime);
            var target = context.Staff.GetValueOrDefault(request.UserId ?? row.UserId)
                ?? throw new ApplicationException("NOT_STAFF", "Only active Staff accounts can be scheduled.", 422);
            var targetZones = zoneIds ?? SwapPlanner.ZoneIds(context, row.ShiftAssignmentId).ToArray();
            await RequirePlacement(target, targetZones, ct);
            if (row.Status == ShiftAssignmentStatus.Scheduled)
                await RequirePublishedCoverage(row.WorkDate, row.ShiftId, row.ShiftAssignmentId, target.UserId, targetZones, ct);
            var previousUser = row.UserId;
            if (request.UserId is { } userId && userId != row.UserId)
            {
                if ((await store.List<ShiftAssignment>(a => a.UserId == userId && a.ShiftId == row.ShiftId && a.WorkDate == row.WorkDate, ct)).Count > 0)
                    throw new ApplicationException("ALREADY_ASSIGNED", $"{target.FullName} already has a row for this shift; assign or reactivate it directly.");
                Allowed(row.Status == ShiftAssignmentStatus.Scheduled
                    ? planner.Checks(context, new(SwapType.Cover, row.UserId, slot, userId, null), clock.UtcNow)
                    : planner.PersonChecks(context, target.FullName, userId, slot, null));
                row.UserId = userId;
                await store.Update(row, ct);
            }
            if (zoneIds is not null) await SetZones(row.ShiftAssignmentId, zoneIds, ct);
            if (row.Status == ShiftAssignmentStatus.Scheduled)
            {
                var when = Describe(slot);
                if (previousUser != row.UserId)
                {
                    await notifier.Broadcast(Removed, "Shift removed", $"You are no longer scheduled for {when}.", [previousUser], "SHIFT_ASSIGNEE", ct);
                    await notifier.Broadcast(Changed, "New shift", $"You are scheduled for {when}.", [row.UserId], "SHIFT_ASSIGNEE", ct);
                }
                else if (zoneIds is not null)
                    await notifier.Broadcast(Changed, "Shift zone changed", $"Your zone for {when} changed.", [row.UserId], "SHIFT_ASSIGNEE", ct);
            }
            return 0;
        }, ct);
        return await View(id, ct);
    }

    /// <summary>Cancels an assignment before the 24-hour cutoff; pending swap requests on it are cancelled too.</summary>
    public async Task<ScheduledShiftView> Cancel(Guid id, CancelAssignmentRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        Rules.Optional(request.Reason, 1000, "Reason");
        await store.Transaction(async () =>
        {
            var row = UseCase.Found(await store.Find<ShiftAssignment>(id, ct));
            var context = await planner.Load(row.WorkDate, row.WorkDate, ct);
            var slot = UseCase.Found(planner.Slot(context, row));
            Editable(slot, clock.UtcNow, throwIfNot: true);
            var now = clock.UtcNow; var wasPublished = row.Status == ShiftAssignmentStatus.Scheduled;
            if (wasPublished) await RequirePublishedCoverage(row.WorkDate, row.ShiftId, row.ShiftAssignmentId, null, [], ct);
            row.Status = ShiftAssignmentStatus.Cancelled;
            await store.Update(row, ct);
            await SetZones(row.ShiftAssignmentId, [], ct);
            var pending = SwapStatus.Pending;
            foreach (var swap in await store.List<ShiftSwapRequest>(r => pending.Contains(r.Status) && (r.RequesterShiftAssignmentId == id || r.TargetShiftAssignmentId == id), ct))
            {
                swap.Status = SwapStatus.Cancelled; swap.CancelledByUserId = current.UserId; swap.CancelledAt = now;
                swap.CancellationReason = "The Manager cancelled an affected shift.";
                await store.Update(swap, ct);
                await notifier.Broadcast(ShiftSwaps.Cancelled, "Shift swap cancelled", $"The Manager cancelled {Describe(slot)}, so the swap request was cancelled.",
                    new[] { swap.RequestedByUserId, swap.TargetUserId }.OfType<Guid>(), "SWAP_PARTICIPANT", ct);
            }
            if (wasPublished)
            {
                var reason = string.IsNullOrWhiteSpace(request.Reason) ? "" : $" Reason: {request.Reason.Trim()}";
                await notifier.Broadcast(Removed, "Shift cancelled", $"Your shift {Describe(slot)} was cancelled.{reason}", [row.UserId], "SHIFT_ASSIGNEE", ct);
            }
            return 0;
        }, ct);
        return await View(id, ct);
    }

    /// <summary>Publishes future DRAFT assignments atomically before their 24-hour cutoff; refused while an eligible Zone is below minimum.</summary>
    public async Task<PublishScheduleResult> Publish(PublishScheduleRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        ShiftRules.Range(request.From, request.To);
        return await store.Transaction(async () =>
        {
            var now = clock.UtcNow;
            var context = await planner.Load(request.From, request.To, ct);
            var drafts = context.Assignments.Where(a => a.Status == ShiftAssignmentStatus.Draft && a.WorkDate >= request.From && a.WorkDate <= request.To)
                .Select(a => planner.Slot(context, a)).OfType<SwapSlot>().Where(s => s.StartsAt > now).ToList();
            // Fail the entire publish before changing rows or sending notifications; never silently omit a late future draft.
            foreach (var slot in drafts) RequireNotice(slot, now);
            var zones = await ActiveZones(context, ct);
            var gaps = Coverage(context, zones, request.From, request.To)
                .Where(c => c.BelowMinimum && ShiftRules.CanChange(calendar.Window(c.WorkDate, context.Shifts[c.ShiftId].StartTime, context.Shifts[c.ShiftId].EndTime).StartsAt, now)).ToList();
            if (gaps.Count > 0)
                throw new ApplicationException("COVERAGE_GAPS", $"{gaps.Count} Zone shift(s) are below the minimum staff: "
                    + string.Join("; ", gaps.Take(5).Select(g => $"{g.ZoneName} · {g.ShiftName} {g.WorkDate:dd/MM} {g.Planned}/{g.MinStaff}")) + (gaps.Count > 5 ? "; …" : "."));
            var cashierIds = await CashierSpecialties(ct);
            // Recheck the current roster, leave and hours before publishing seeded or previously valid drafts.
            foreach (var shift in context.Shifts.Values.Where(s => s.Status == WorkShiftStatus.Active
                         && s.WeekStart >= ShiftRules.WeekStart(request.From) && s.WeekStart <= ShiftRules.WeekStart(request.To)))
            {
                ShiftRules.WorkShift(shift.Name, shift.StartTime, shift.EndTime);
                await RequireAvailableWorkShiftTime(shift.SupermarketId, shift.WeekStart, shift.StartTime, shift.EndTime, shift.ShiftId, ct);
            }
            foreach (var slot in context.Assignments.Where(a => a.WorkDate >= request.From && a.WorkDate <= request.To)
                         .Select(a => planner.Slot(context, a)).OfType<SwapSlot>().Where(s => s.StartsAt > now))
            {
                var user = context.Staff.GetValueOrDefault(slot.Assignment.UserId)
                    ?? throw new ApplicationException("NOT_STAFF", "Only active Staff accounts can be published.", 422);
                if (slot.Shift.Status != WorkShiftStatus.Active) throw new ApplicationException("SHIFT_INACTIVE", "The schedule includes an inactive Work Shift.");
                ShiftRules.WorkShift(slot.Shift.Name, slot.Shift.StartTime, slot.Shift.EndTime);
                Allowed(planner.PersonChecks(context, user.FullName, user.UserId, slot, null));
                var assignedZones = SwapPlanner.ZoneIds(context, slot.Assignment.ShiftAssignmentId);
                if (assignedZones.Count != 1 || !zones.TryGetValue(assignedZones[0], out var assignedZone) || assignedZone.Status != "ACTIVE")
                    throw new ApplicationException("ZONE_REQUIRED", "Each Staff assignment must have exactly one active Zone.", 422);
                if (slot.Assignment.Status == ShiftAssignmentStatus.Draft) CheckPlacement(user, assignedZone, cashierIds);
            }
            foreach (var slot in drafts)
            {
                slot.Assignment.Status = ShiftAssignmentStatus.Scheduled;
                await store.Update(slot.Assignment, ct);
            }
            var byUser = drafts.GroupBy(s => s.Assignment.UserId).ToList();
            foreach (var group in byUser)
                await notifier.Broadcast(Published, "Schedule published",
                    $"{group.Count()} new shift(s) from {request.From:dd/MM} to {request.To:dd/MM}, first: {Describe(group.OrderBy(s => s.StartsAt).First())}.", [group.Key], "SHIFT_ASSIGNEE", ct);
            return new PublishScheduleResult(request.From, request.To, drafts.Count, byUser.Count);
        }, ct);
    }

    public async Task<UnavailabilityView[]> Unavailability(DateOnly? from, DateOnly? to, Guid? userId, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        var today = calendar.Today(clock.UtcNow);
        var start = from ?? today; var end = to ?? start.AddDays(30);
        ShiftRules.Range(start, end);
        var fromUtc = calendar.DayStart(start); var toUtc = calendar.DayStart(end.AddDays(1));
        var rows = await store.List<StaffUnavailability>(u => u.EndAt > fromUtc && u.StartAt < toUtc && (userId == null || u.UserId == userId), ct);
        var ids = rows.Select(r => r.UserId).Distinct().ToList();
        var names = (await store.List<UserAccount>(u => ids.Contains(u.UserId), ct)).ToDictionary(u => u.UserId, u => u.FullName);
        return rows.OrderBy(r => r.StartAt).Select(r => new UnavailabilityView(r.UnavailabilityId, r.UserId, names.GetValueOrDefault(r.UserId) ?? "", r.StartAt, r.EndAt, r.Note, r.CreatedAt)).ToArray();
    }

    /// <summary>Approved leave (BR-35). Refused while the person still has live assignments in that period, so the Manager reassigns them first.</summary>
    public async Task<UnavailabilityView> AddUnavailability(UnavailabilityRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        var start = DateTime.SpecifyKind(request.StartAt.ToUniversalTime(), DateTimeKind.Utc); var end = DateTime.SpecifyKind(request.EndAt.ToUniversalTime(), DateTimeKind.Utc);
        Rules.Require(end > start, "INVALID_RANGE", "The end must be after the start.");
        Rules.Require(end > clock.UtcNow, "INVALID_RANGE", "Leave must end in the future.");
        Rules.Optional(request.Note, 1000, "Note");
        var id = await store.Transaction(async () =>
        {
            var from = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, calendar.TimeZone));
            var to = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(end, calendar.TimeZone));
            var context = await planner.Load(from, to, ct);
            var user = context.Staff.GetValueOrDefault(request.UserId) ?? throw new ApplicationException("NOT_STAFF", "Only active Staff accounts can have leave recorded.", 422);
            var clashes = context.Assignments.Where(a => a.UserId == user.UserId).Select(a => planner.Slot(context, a)).OfType<SwapSlot>()
                .Where(s => s.StartsAt < end && start < s.EndsAt && s.EndsAt > clock.UtcNow).OrderBy(s => s.StartsAt).ToList();
            if (clashes.Count > 0)
                throw new ApplicationException("LEAVE_CONFLICTS_SCHEDULE", $"{user.FullName} is scheduled during this leave: "
                    + string.Join("; ", clashes.Select(Describe)) + ". Reassign or cancel those shifts first.");
            var row = new StaffUnavailability { UnavailabilityId = Guid.NewGuid(), UserId = user.UserId, StartAt = start, EndAt = end,
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(), CreatedAt = clock.UtcNow };
            await store.Add(row, ct);
            return row.UnavailabilityId;
        }, ct);
        return (await Unavailability(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(start, calendar.TimeZone)), null, request.UserId, ct)).Single(v => v.UnavailabilityId == id);
    }

    public async Task RemoveUnavailability(Guid id, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        await store.Transaction(async () =>
        {
            await store.Remove(UseCase.Found(await store.Find<StaffUnavailability>(id, ct)), ct);
            return 0;
        }, ct);
    }

    private static WorkShiftView WorkShift(Shift s, bool inUse) => new(s.ShiftId, s.WeekStart, s.Name, s.StartTime, s.EndTime, ShiftRules.Hours(s.StartTime, s.EndTime), s.Status, inUse);
    private async Task<ScheduledShiftView> View(Guid id, CancellationToken ct)
    {
        var row = UseCase.Found(await store.Find<ShiftAssignment>(id, ct));
        // Cancelled rows are not in the schedule range read, so build the view from the row itself.
        var schedule = await Schedule(row.WorkDate, row.WorkDate, ct);
        return schedule.Assignments.SingleOrDefault(a => a.ShiftAssignmentId == id) ?? await CancelledView(row, ct);
    }
    private async Task<ScheduledShiftView> CancelledView(ShiftAssignment row, CancellationToken ct)
    {
        var shift = UseCase.Found(await store.Find<Shift>(row.ShiftId, ct));
        var (startsAt, endsAt) = calendar.Window(row.WorkDate, shift.StartTime, shift.EndTime);
        var name = (await store.Find<UserAccount>(row.UserId, ct))?.FullName ?? "";
        return new(row.ShiftAssignmentId, row.UserId, name, shift.ShiftId, shift.Name, row.WorkDate, startsAt, endsAt, row.Status, row.CheckInAt, [], false, null, row.UpdatedAt);
    }
    private static bool Editable(SwapSlot slot, DateTime now, bool throwIfNot = false)
    {
        var editable = slot.Assignment.Status is ShiftAssignmentStatus.Draft or ShiftAssignmentStatus.Scheduled && ShiftRules.CanChange(slot.StartsAt, now) && slot.Assignment.CheckInAt is null;
        if (!editable && throwIfNot)
        {
            if (slot.StartsAt > now) RequireNotice(slot, now);
            throw new ApplicationException("SHIFT_LOCKED", "Only a draft or published assignment that has not checked in can be changed.");
        }
        return editable;
    }
    private async Task Changeable(SwapSlot slot, CancellationToken ct)
    {
        Editable(slot, clock.UtcNow, throwIfNot: true);
        var id = slot.Assignment.ShiftAssignmentId; var now = clock.UtcNow; var pending = SwapStatus.Pending;
        if ((await store.List<ShiftSwapRequest>(r => pending.Contains(r.Status) && (r.ExpiresAt == null || r.ExpiresAt > now)
                && (r.RequesterShiftAssignmentId == id || r.TargetShiftAssignmentId == id), ct)).Count > 0)
            throw new ApplicationException("SWAP_PENDING", "A shift swap request is pending on this shift; wait for it to be decided or cancel the shift.");
    }
    private void Future(SwapSlot slot)
    {
        if (slot.StartsAt <= clock.UtcNow) throw new ApplicationException("SHIFT_LOCKED", "A shift that has started cannot be scheduled or changed (BR-35).");
        RequireNotice(slot, clock.UtcNow);
    }
    private static void RequireNotice(SwapSlot slot, DateTime now)
    {
        if (!ShiftRules.CanChange(slot.StartsAt, now))
            throw new ApplicationException("SCHEDULE_DEADLINE", $"Assign, publish and assignment changes must be completed 24 hours before {slot.Shift.Name} on {slot.Assignment.WorkDate:yyyy-MM-dd}. The assignment deadline has passed.");
    }
    private static void Allowed(List<SwapCheckView> checks)
    {
        var failed = checks.Where(c => !c.Passed).ToList();
        if (failed.Count > 0) throw new ApplicationException("SCHEDULE_CONFLICT", string.Join(" ", failed.Select(c => c.Message)));
    }
    private static void RequireWorkShiftWeek(Shift shift, DateOnly workDate)
    {
        if (shift.WeekStart != ShiftRules.WeekStart(workDate))
            throw new ApplicationException("WORK_SHIFT_WEEK_MISMATCH", "Choose a Work Shift configured for the assignment week.", 422);
    }
    private static Guid[] ZoneList(Guid[]? zoneIds)
    {
        var ids = (zoneIds ?? []).Where(z => z != Guid.Empty).Distinct().ToArray();
        Rules.Require(ids.Length > 0, "ZONE_REQUIRED", "Assign one Zone.");
        if (ids.Length > 1)
            throw new ApplicationException("MULTIPLE_ZONES_NOT_ALLOWED", "Assign exactly one Zone to each Staff shift.", 422);
        return ids;
    }
    private async Task<HashSet<Guid>> CashierSpecialties(CancellationToken ct) =>
        (await store.List<StaffSpecialty>(ct: ct)).Where(IsCashier).Select(s => s.SpecialtyId).ToHashSet();

    private static void CheckPlacement(UserAccount user, Zone zone, HashSet<Guid> cashierIds)
    {
        if (zone.ZoneType != "CHECKOUT" && user.SpecialtyId is { } id && cashierIds.Contains(id))
            throw new ApplicationException("CASHIER_CHECKOUT_ONLY", "Cashiers can only be assigned to checkout zones.", 422);
    }

    private async Task RequirePlacement(UserAccount user, Guid[] zoneIds, CancellationToken ct)
    {
        var found = await store.List<Zone>(z => zoneIds.Contains(z.ZoneId) && z.Status == "ACTIVE", ct);
        if (zoneIds.Length != 1 || found.Count != 1) throw new ApplicationException("ZONE_NOT_FOUND", "Choose one active Zone.", 422);
        CheckPlacement(user, found.Single(), await CashierSpecialties(ct));
    }
    /// <summary>Keeps the selected Zone row, ends other active rows and adds the selected Zone when needed.</summary>
    private async Task SetZones(Guid assignmentId, Guid[] zoneIds, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var active = await store.List<StaffZoneAssignment>(z => z.ShiftAssignmentId == assignmentId && z.UnassignedAt == null, ct);
        foreach (var row in active.Where(z => !zoneIds.Contains(z.ZoneId)))
        {
            row.UnassignedAt = now; row.Status = "INACTIVE";
            await store.Update(row, ct);
        }
        foreach (var zoneId in zoneIds.Where(z => active.All(a => a.ZoneId != z)))
            await store.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(), ShiftAssignmentId = assignmentId, ZoneId = zoneId, Status = "ACTIVE", AssignedAt = now }, ct);
    }
    private async Task<Dictionary<Guid, Zone>> ActiveZones(SwapContext context, CancellationToken ct)
    {
        var zones = (await store.List<Zone>(z => z.Status == "ACTIVE", ct)).ToDictionary(z => z.ZoneId);
        foreach (var (id, zone) in context.Zones) zones.TryAdd(id, zone);
        return zones;
    }
    private ZoneCoverageView[] Coverage(SwapContext context, Dictionary<Guid, Zone> zones, DateOnly from, DateOnly to)
    {
        var rows = context.Assignments.Where(a => a.WorkDate >= from && a.WorkDate <= to).ToList();
        var used = rows.Select(a => a.ShiftId).ToHashSet();
        var result = new List<ZoneCoverageView>();
        for (var day = from; day <= to; day = day.AddDays(1))
            foreach (var shift in context.Shifts.Values
                .Where(s => s.WeekStart == ShiftRules.WeekStart(day) && (s.Status == WorkShiftStatus.Active || used.Contains(s.ShiftId)))
                .OrderBy(s => s.StartTime))
                foreach (var zone in zones.Values.Where(z => z.Status == "ACTIVE").OrderBy(z => z.Code))
                {
                    var here = rows.Where(a => a.ShiftId == shift.ShiftId && a.WorkDate == day && SwapPlanner.ZoneIds(context, a.ShiftAssignmentId).Contains(zone.ZoneId)).ToList();
                    var planned = here.Select(a => a.UserId).Distinct().Count();
                    result.Add(new(day, shift.ShiftId, shift.Name, zone.ZoneId, zone.Name, ShiftRules.MinimumZoneStaff, planned,
                        here.Where(a => a.Status == ShiftAssignmentStatus.Scheduled).Select(a => a.UserId).Distinct().Count(), planned < ShiftRules.MinimumZoneStaff));
                }
        return result.ToArray();
    }
    private async Task RequirePublishedCoverage(DateOnly day, Guid shiftId, Guid changingId, Guid? replacementUserId, Guid[] replacementZones, CancellationToken ct)
    {
        var context = await planner.Load(day, day, ct);
        // Retired legacy templates can be cleared before planning their replacements.
        if (context.Shifts[shiftId].Status != WorkShiftStatus.Active) return;
        var zones = await ActiveZones(context, ct);
        var gaps = zones.Values.Where(z => z.Status == "ACTIVE" && context.Assignments
            .Where(a => a.WorkDate == day && a.ShiftId == shiftId && a.Status == ShiftAssignmentStatus.Scheduled
                && a.ShiftAssignmentId != changingId && SwapPlanner.ZoneIds(context, a.ShiftAssignmentId).Contains(z.ZoneId))
            .Select(a => a.UserId).Concat(replacementUserId is { } userId && replacementZones.Contains(z.ZoneId) ? [userId] : [])
            .Distinct().Count() < ShiftRules.MinimumZoneStaff).ToArray();
        if (gaps.Length > 0)
            throw new ApplicationException("COVERAGE_GAPS", "Published coverage must retain at least 1 Staff member per active Zone: "
                + string.Join("; ", gaps.Select(g => $"{g.Name} · {context.Shifts[shiftId].Name} {day:dd/MM}")));
    }
    private string Describe(SwapSlot slot)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(slot.StartsAt, calendar.TimeZone);
        return $"{slot.Shift.Name} {slot.Assignment.WorkDate:ddd dd/MM} {local:HH:mm}";
    }
}
