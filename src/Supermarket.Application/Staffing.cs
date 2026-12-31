using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record StaffingApproval(Guid ShiftId, DateOnly WorkDate, Guid ZoneId, Guid SpecialtyId, int RequiredStaff, DateOnly[]? WorkDates = null);
public sealed record StaffingChange(int RequiredStaff, int ExpectedRequiredStaff);
public sealed record StaffingView(Guid Id, Guid RecommendationId, Guid ShiftId, DateOnly WorkDate, Guid ZoneId,
    string ZoneName, string Specialty, int RequiredStaff, int Planned, int Published, Guid SpecialtyId, int? Capacity, bool ShiftPublished)
{
    public string Progress => Published >= RequiredStaff ? "FULFILLED" : ShiftPublished ? "UNDERSTAFFED" : "PLANNING";
}
public sealed record StaffingOption(Guid ZoneId, string ZoneName, Guid SpecialtyId, string Specialty, int? Capacity, bool Checkout);

public sealed partial class RecommendationWork
{
    private async Task<Dictionary<Guid, StaffingContext>> StaffingSignals(
        AnalyticsWindow window, IEnumerable<HistoricalAnalysisGroup> groups, CancellationToken ct)
    {
        var result = new Dictionary<Guid, StaffingContext>();
        var eligible = groups.Where(g => g.Evidence.DataScope == "LIVE" && g.Evidence.Source == HistoricalRecommendationReader.Events
            && g.Records.Length > 0).ToArray();
        if (eligible.Length == 0) return result;
        var start = window.From.AddDays(-1);
        var scheduled = await store.List<ShiftAssignment>(a => a.WorkDate >= start && a.WorkDate <= window.To
            && a.Status == ShiftAssignmentStatus.Scheduled, ct);
        var ids = scheduled.Select(a => a.ShiftAssignmentId).ToArray();
        var zones = (await store.List<StaffZoneAssignment>(z => ids.Contains(z.ShiftAssignmentId), ct)).ToLookup(z => z.ZoneId);
        var shiftIds = scheduled.Select(a => a.ShiftId).Distinct().ToArray();
        var shifts = (await store.List<Shift>(s => shiftIds.Contains(s.ShiftId), ct)).ToDictionary(s => s.ShiftId);
        var counters = (await store.List<CheckoutCounter>(c => c.IsEnabled, ct)).ToLookup(c => c.ZoneId);
        var traffic = new Dictionary<Guid, IReadOnlyList<TrafficSample>>();
        foreach (var group in eligible)
        {
            var zone = group.Evidence.ZoneId;
            var assigned = zones[zone].ToLookup(a => a.ShiftAssignmentId);
            var slots = scheduled.Where(a => assigned.Contains(a.ShiftAssignmentId)).Select(a =>
            {
                var shift = shifts[a.ShiftId];
                return (a.UserId, Assignment: a, Time: calendar.Window(a.WorkDate, shift.StartTime, shift.EndTime));
            }).ToArray();
            var verified = new List<int>();
            var counts = group.Records.Select(record =>
            {
                var at = record.RecordedAt;
                var roster = slots.Where(s => s.Time.StartsAt <= at && at < s.Time.EndsAt
                    && assigned[s.Assignment.ShiftAssignmentId].Any(z => z.AssignedAt <= at
                        && (z.UnassignedAt > at || z.UnassignedAt == null && z.Status == "ACTIVE"))).ToArray();
                if (roster.Length > 0 && roster.All(s => s.Assignment.CheckInAt < s.Assignment.CheckOutAt))
                    verified.Add(roster.Where(s => s.Assignment.CheckInAt <= at && at < s.Assignment.CheckOutAt)
                        .Select(s => s.UserId).Distinct().Count());
                return roster.Select(s => s.UserId).Distinct().Count();
            }).ToArray();
            if (!traffic.TryGetValue(zone, out var samples))
                traffic[zone] = samples = await historical.Traffic(zone, window, ct);
            result[group.Records[0].RecordId] = new(counters[zone].Count(), counts.Length,
                Math.Round(counts.Average(), 1), counts.Count(n => n == 0),
                TrafficComparison.Compare(zone, group.Records.Select(r => r.RecordedAt), samples),
                verified.Count == 0 ? null : Math.Round(verified.Average(), 1), verified.Count,
                await PriorImpact(group.Evidence, ct));
        }
        return result;
    }

    public async Task<StaffingOption[]> StaffingOptions(CancellationToken ct)
    {
        UseCase.Manager(user);
        if (!await store.StaffingReady(ct))
            throw new ApplicationException("STAFFING_NOT_READY", "Staffing approvals require database update V28.", 503);
        var id = await StoreId(ct);
        var floors = (await store.List<Floor>(f => f.SupermarketId == id, ct)).Select(f => f.FloorId).ToHashSet();
        var specialties = await store.List<StaffSpecialty>(s => s.Code == "SPC-02" || s.Code == "FLOOR_STAFF"
            || s.Code == "SPC-01" || s.Code == "CASHIER", ct);
        var counters = (await store.List<CheckoutCounter>(c => c.IsEnabled, ct)).ToLookup(c => c.ZoneId);
        static bool Cashier(StaffSpecialty s) => s.Code is "SPC-01" or "CASHIER";
        return (from zone in await store.List<Zone>(z => z.Status == "ACTIVE", ct)
                where floors.Contains(zone.FloorId)
                from specialty in specialties
                where !Cashier(specialty) || zone.ZoneType == "CHECKOUT" && counters[zone.ZoneId].Any()
                orderby zone.Name, specialty.Name
                select new StaffingOption(zone.ZoneId, zone.Name, specialty.SpecialtyId, specialty.Name,
                    Cashier(specialty) ? counters[zone.ZoneId].Count() : null, zone.ZoneType == "CHECKOUT")).ToArray();
    }

    public Task<Guid> ApproveStaffing(Guid id, StaffingApproval request, CancellationToken ct)
    {
        UseCase.Manager(user);
        return store.Transaction(async () =>
        {
            var storeId = await StoreId(ct);
            var row = await Find(id, storeId, ct);
            if (row.Status != RecommendationStatus.Accepted || ReadHistorical(row) is not { } history
                || history.Evidence.DataScope != "LIVE" || history.Evidence.Source != HistoricalRecommendationReader.Events
                || row.RecommendationType is not (HistoricalRecommendationReader.ReviewCoverage or HistoricalRecommendationReader.InspectZone))
                throw new ApplicationException("STAFFING_SOURCE", "Accept a live staffing or congestion suggestion first.", 409);
            if (await store.Count<StaffingRequirement>(r => r.RecommendationId == id && r.Status == "APPROVED", ct) > 0)
                throw new ApplicationException("STAFFING_DUPLICATE", "This recommendation already has a staffing target.", 409);
            var pattern = history.Evidence;
            if (pattern.Assessment is { CanPlanStaffing: false })
                throw new ApplicationException("STAFFING_SOURCE", "A repeated time slot is required for staffing.", 409);
            var window = await AnalyticsWindowResolver.Resolve(new(pattern.From, pattern.To, pattern.FilterZoneId), store, clock, calendar, ct);
            if (!(await historical.Read(storeId, window with { ZoneId = pattern.ZoneId }, pattern.Source, ct, pattern.DataScope, pattern.EvidenceVersion))
                .Any(current => (current with { FilterZoneId = pattern.FilterZoneId }) == pattern))
                throw EvidenceUnavailable();

            if ((await PlanState(pattern, ct)).Active is { } plan && plan.RecommendationId != id)
                throw new ApplicationException("STAFFING_DUPLICATE", "A staffing plan already exists. Open Schedule.", 409);
            var option = (await StaffingOptions(ct)).SingleOrDefault(o => o.ZoneId == request.ZoneId && o.SpecialtyId == request.SpecialtyId);
            if (option is null || request.RequiredStaff < 1 || request.RequiredStaff > option.Capacity
                || (request.ZoneId != pattern.ZoneId && (row.RecommendationType != HistoricalRecommendationReader.ReviewCoverage
                    || (await store.Find<Zone>(request.ZoneId, ct))?.ZoneType != "CHECKOUT")))
                throw new ApplicationException("STAFFING_TARGET", "Select a role and total that fit this zone.", 422);
            var shift = UseCase.Found(await store.Find<Shift>(request.ShiftId, ct));
            var dates = (request.WorkDates is { Length: > 0 } days ? days : [request.WorkDate]).Distinct().Order().ToArray();
            if (shift.SupermarketId != storeId || shift.Status != WorkShiftStatus.Active || dates.Any(day => day.Year < 2000
                || shift.WeekStart != ShiftRules.WeekStart(day)
                || !ShiftRules.CanChange(calendar.Window(day, shift.StartTime, shift.EndTime).StartsAt, clock.UtcNow)))
                throw new ApplicationException("STAFFING_SHIFT", "Select an active shift more than 24 hours ahead.", 422);
            if (await store.Count<StaffingRequirement>(r => r.Status == "APPROVED" && dates.Contains(r.WorkDate)
                && r.ShiftId == request.ShiftId && r.ZoneId == request.ZoneId && r.SpecialtyId == request.SpecialtyId, ct) > 0)
                throw new ApplicationException("STAFFING_DUPLICATE", "Already approved for this shift.", 409);
            var first = Guid.Empty;
            foreach (var day in dates)
            {
                var requirement = new StaffingRequirement
                {
                    StaffingRequirementId = Guid.NewGuid(), RecommendationId = id, WorkDate = day, ShiftId = shift.ShiftId,
                    ZoneId = option.ZoneId, SpecialtyId = option.SpecialtyId, RequiredStaff = request.RequiredStaff,
                    ApprovedAt = clock.UtcNow, ApprovedBy = user.UserId
                };
                await store.Add(requirement, ct);
                await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = user.UserId, Action = "STAFFING_APPROVED",
                    EntityType = "StaffingRequirement", EntityId = requirement.StaffingRequirementId, ResultStatus = "SUCCESS",
                    NewValuesJson = System.Text.Json.JsonSerializer.Serialize(requirement, Json), CreatedAt = clock.UtcNow }, ct);
                if (first == Guid.Empty) first = requirement.StaffingRequirementId;
            }
            return first;
        }, ct);
    }
}

public sealed partial class ShiftPlanning
{
    private async Task<StaffingRequirement[]> Requirements(DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (!await store.StaffingReady(ct)) return [];
        return (await store.List<StaffingRequirement>(r => r.WorkDate >= from && r.WorkDate <= to && r.Status == "APPROVED", ct))
            .OrderBy(r => r.WorkDate).ThenBy(r => r.ApprovedAt).ThenBy(r => r.StaffingRequirementId).ToArray();
    }

    private static int Matching(SwapContext context, StaffingRequirement r, bool published = false) =>
        context.Assignments.Where(a => a.WorkDate == r.WorkDate && a.ShiftId == r.ShiftId
            && (!published || a.Status == ShiftAssignmentStatus.Scheduled)
            && context.Staff.GetValueOrDefault(a.UserId)?.SpecialtyId == r.SpecialtyId
            && SwapPlanner.ZoneIds(context, a.ShiftAssignmentId).Contains(r.ZoneId))
            .Select(a => a.UserId).Distinct().Count();

    private async Task<StaffingView[]> StaffingViews(SwapContext context, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (current.Role != "MANAGER") return [];
        var requirements = await Requirements(from, to, ct);
        if (requirements.Length == 0) return [];
        var specialties = (await store.List<StaffSpecialty>(ct: ct)).ToDictionary(s => s.SpecialtyId);
        var zones = (await store.List<Zone>(ct: ct)).ToDictionary(z => z.ZoneId);
        var counters = (await store.List<CheckoutCounter>(c => c.IsEnabled, ct)).ToLookup(c => c.ZoneId);
        var publishedSlots = context.Assignments.Where(a => a.Status == ShiftAssignmentStatus.Scheduled)
            .Select(a => (a.WorkDate, a.ShiftId)).ToHashSet();
        return requirements.Select(r => new StaffingView(r.StaffingRequirementId, r.RecommendationId, r.ShiftId, r.WorkDate,
            r.ZoneId, zones[r.ZoneId].Name, specialties[r.SpecialtyId].Name, r.RequiredStaff, Matching(context, r), Matching(context, r, true),
            r.SpecialtyId, IsCashier(specialties[r.SpecialtyId]) ? counters[r.ZoneId].Count() : null,
            publishedSlots.Contains((r.WorkDate, r.ShiftId)))).ToArray();
    }

    private async Task RequireUnfulfilled(StaffingRequirement target, CancellationToken ct)
    {
        var context = await planner.Load(target.WorkDate, target.WorkDate, ct);
        if (Matching(context, target, published: true) >= target.RequiredStaff)
            throw new ApplicationException("STAFFING_FULFILLED", "Target already fulfilled. Refresh the schedule.", 409);
    }

    public Task<bool> UpdateStaffing(Guid id, StaffingChange request, CancellationToken ct)
    {
        UseCase.Manager(current);
        return store.Transaction(async () =>
        {
            var r = UseCase.Found(await store.Find<StaffingRequirement>(id, ct));
            var shift = UseCase.Found(await store.Find<Shift>(r.ShiftId, ct));
            var zone = UseCase.Found(await store.Find<Zone>(r.ZoneId, ct));
            var specialty = UseCase.Found(await store.Find<StaffSpecialty>(r.SpecialtyId, ct));
            if (r.Status != "APPROVED" || r.RequiredStaff != request.ExpectedRequiredStaff)
                throw new ApplicationException("STAFFING_CHANGED", "Target changed. Refresh the schedule.", 409);
            if (shift.Status != WorkShiftStatus.Active || shift.WeekStart != ShiftRules.WeekStart(r.WorkDate)
                || zone.Status != "ACTIVE" || !ShiftRules.CanChange(calendar.Window(r.WorkDate, shift.StartTime, shift.EndTime).StartsAt, clock.UtcNow))
                throw new ApplicationException("STAFFING_LOCKED", "This requirement is locked.", 409);
            await RequireUnfulfilled(r, ct);
            if (request.RequiredStaff < 1 || IsCashier(specialty) && (zone.ZoneType != "CHECKOUT"
                || request.RequiredStaff > await store.Count<CheckoutCounter>(c => c.ZoneId == r.ZoneId && c.IsEnabled, ct)))
                throw new ApplicationException("STAFFING_TARGET", "Check the target and enabled counters.", 422);
            if (request.RequiredStaff == r.RequiredStaff) return true;
            var before = System.Text.Json.JsonSerializer.Serialize(r);
            r.RequiredStaff = request.RequiredStaff;
            r.ApprovedAt = clock.UtcNow;
            r.ApprovedBy = current.UserId;
            await store.Update(r, ct);
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "STAFFING_UPDATED",
                EntityType = "StaffingRequirement", EntityId = id, ResultStatus = "SUCCESS", CreatedAt = clock.UtcNow,
                OldValuesJson = before, NewValuesJson = System.Text.Json.JsonSerializer.Serialize(r) }, ct);
            return true;
        }, ct);
    }

    public Task<bool> CancelStaffing(Guid id, CancellationToken ct)
    {
        UseCase.Manager(current);
        return store.Transaction(async () =>
        {
            var r = UseCase.Found(await store.Find<StaffingRequirement>(id, ct));
            var shift = UseCase.Found(await store.Find<Shift>(r.ShiftId, ct));
            if (r.Status != "APPROVED" || !ShiftRules.CanChange(calendar.Window(r.WorkDate, shift.StartTime, shift.EndTime).StartsAt, clock.UtcNow))
                throw new ApplicationException("STAFFING_LOCKED", "This requirement is locked.", 409);
            await RequireUnfulfilled(r, ct);
            r.Status = "CANCELLED";
            await store.Update(r, ct);
            await store.Add(new AuditLog { AuditLogId = Guid.NewGuid(), UserId = current.UserId, Action = "STAFFING_CANCELLED",
                EntityType = "StaffingRequirement", EntityId = id, ResultStatus = "SUCCESS", CreatedAt = clock.UtcNow }, ct);
            return true;
        }, ct);
    }
}
