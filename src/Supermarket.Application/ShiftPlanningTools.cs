using System.Security.Cryptography;
using System.Text.Json;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed partial class ShiftPlanning
{
    public async Task<AssignmentSuggestions> SuggestAssignments(SuggestAssignmentsRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        return await BuildAssignmentSuggestions(request.WeekStart, ct);
    }

    public async Task<ApplyAssignmentSuggestionsResult> ApplyAssignmentSuggestions(ApplyAssignmentSuggestionsRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        return await store.Transaction(async () =>
        {
            var preview = await BuildAssignmentSuggestions(request.WeekStart, ct);
            RequirePlanningFingerprint(request.ExpectedFingerprint, preview.Fingerprint);
            var end = request.WeekStart.AddDays(6);
            var cancelled = await store.List<ShiftAssignment>(a => a.WorkDate >= request.WeekStart && a.WorkDate <= end
                && a.Status == ShiftAssignmentStatus.Cancelled, ct);
            foreach (var suggestion in preview.Assignments)
            {
                var row = cancelled.SingleOrDefault(a => a.UserId == suggestion.UserId && a.ShiftId == suggestion.ShiftId && a.WorkDate == suggestion.WorkDate);
                var isNew = row is null;
                row ??= new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = suggestion.UserId,
                    ShiftId = suggestion.ShiftId, WorkDate = suggestion.WorkDate };
                row.Status = ShiftAssignmentStatus.Draft;
                row.CheckInAt = null; row.CheckOutAt = null;
                if (isNew) await store.Add(row, ct); else await store.Update(row, ct);
                await SetZones(row.ShiftAssignmentId, [suggestion.ZoneId], ct);
            }
            return new ApplyAssignmentSuggestionsResult(preview.Assignments.Length, preview.Gaps.Length);
        }, ct);
    }

    private async Task<AssignmentSuggestions> BuildAssignmentSuggestions(DateOnly week, CancellationToken ct)
    {
        ShiftRules.Monday(week);
        var end = week.AddDays(6);
        var context = await planner.Load(week, end, ct);
        var zones = (await store.List<Zone>(z => z.Status == "ACTIVE", ct))
            .OrderByDescending(z => z.ZoneType == "CHECKOUT").ThenBy(z => z.Code, StringComparer.Ordinal).ThenBy(z => z.ZoneId).ToArray();
        var specialties = (await store.List<StaffSpecialty>(ct: ct)).ToDictionary(s => s.SpecialtyId);
        var shifts = context.Shifts.Values.Where(s => s.WeekStart == week && s.Status == WorkShiftStatus.Active)
            .OrderBy(s => s.StartTime).ThenBy(s => s.ShiftId).ToArray();
        if (shifts.Length == 0)
            throw new ApplicationException("SOURCE_WEEK_EMPTY", "Configure active Work Shifts for this week first.", 422);
        foreach (var shift in shifts)
        {
            ShiftRules.WorkShift(shift.Name, shift.StartTime, shift.EndTime);
            await RequireAvailableWorkShiftTime(shift.SupermarketId, week, shift.StartTime, shift.EndTime, shift.ShiftId, ct);
        }
        // Capture existing rows before adding in-memory proposals. Published and manual Draft rows are never edited.
        var existing = context.Assignments.OrderBy(a => a.ShiftAssignmentId).Select(a => new
        {
            a.ShiftAssignmentId, a.UserId, a.ShiftId, a.WorkDate, a.Status, a.CheckInAt,
            Zones = SwapPlanner.ZoneIds(context, a.ShiftAssignmentId).Order().ToArray()
        }).ToArray();
        var suggestions = new List<SuggestedAssignment>();
        var gaps = new List<AssignmentSuggestionGap>();
        for (var day = week; day <= end; day = day.AddDays(1))
            foreach (var shift in shifts)
            {
                var probe = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), ShiftId = shift.ShiftId, WorkDate = day };
                var slot = planner.Slot(context, probe)!;
                if (!ShiftRules.CanChange(slot.StartsAt, clock.UtcNow)) continue;
                foreach (var zone in zones)
                {
                    var covered = context.Assignments.Any(a => a.ShiftId == shift.ShiftId && a.WorkDate == day
                        && SwapPlanner.ZoneIds(context, a.ShiftAssignmentId).Contains(zone.ZoneId));
                    if (covered) continue;
                    var assessed = context.Staff.Values
                        .Select(user => new { User = user,
                            Cashier = user.SpecialtyId is { } specialtyId && specialties.TryGetValue(specialtyId, out var specialty) && IsCashier(specialty) })
                        .Where(candidate => !candidate.Cashier || zone.ZoneType == "CHECKOUT")
                        .Select(candidate => new { candidate.User, candidate.Cashier,
                            Checks = planner.PersonChecks(context, candidate.User.FullName, candidate.User.UserId, slot, null) }).ToArray();
                    var candidates = assessed.Where(candidate => candidate.Checks.All(c => c.Passed))
                        .Select(candidate => new { candidate.User, candidate.Cashier,
                            Hours = planner.WeeklyHours(context, candidate.User.UserId, slot, null) })
                        // Placement preference, not a new specialty restriction on Zone coverage.
                        .OrderByDescending(candidate => candidate.Cashier == (zone.ZoneType == "CHECKOUT"))
                        .ThenBy(candidate => candidate.Hours).ThenBy(candidate => candidate.User.FullName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(candidate => candidate.User.UserId).ToArray();
                    if (candidates.FirstOrDefault() is not { } chosen)
                    {
                        var reason = assessed.Length == 0
                            ? context.Staff.Count == 0 ? "No active Staff" : "Cashiers: Checkout only"
                            : SuggestionGapReason(assessed.SelectMany(candidate => candidate.Checks));
                        gaps.Add(new(shift.ShiftId, shift.Name, day, zone.ZoneId, zone.Name, reason));
                        continue;
                    }
                    var user = chosen.User;
                    // Each proposal participates in subsequent overlap, daily-hour and weekly-hour checks.
                    var row = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = user.UserId,
                        ShiftId = shift.ShiftId, WorkDate = day, Status = ShiftAssignmentStatus.Draft };
                    context.Assignments.Add(row);
                    context.ZoneRows.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(),
                        ShiftAssignmentId = row.ShiftAssignmentId, ZoneId = zone.ZoneId, Status = "ACTIVE", AssignedAt = clock.UtcNow });
                    suggestions.Add(new(user.UserId, user.FullName, user.SpecialtyId is { } id ? specialties.GetValueOrDefault(id)?.Name ?? "Not assigned" : "Not assigned",
                        shift.ShiftId, shift.Name, day, zone.ZoneId, zone.Name, chosen.Hours));
                }
            }
        var requirements = await Requirements(week, end, ct);
        var enabledCounters = requirements.Length == 0 ? null
            : (await store.List<CheckoutCounter>(c => c.IsEnabled, ct)).ToLookup(c => c.ZoneId);
        // Finish baseline coverage for the entire week before allocating any extra hours.
        foreach (var r in requirements)
        {
            var zone = zones.SingleOrDefault(z => z.ZoneId == r.ZoneId);
            var shift = context.Shifts[r.ShiftId];
            var slot = planner.Slot(context, new ShiftAssignment { ShiftId = r.ShiftId, WorkDate = r.WorkDate })!;
            var specialty = specialties[r.SpecialtyId];
            var shortfall = r.RequiredStaff - Matching(context, r);
            if (shortfall <= 0) continue;
            var cashier = IsCashier(specialty);
            var capacity = cashier ? enabledCounters![r.ZoneId].Count() : int.MaxValue;
            if (zone is null || !shifts.Contains(shift) || !ShiftRules.CanChange(slot.StartsAt, clock.UtcNow)
                || cashier && (zone.ZoneType != "CHECKOUT" || r.RequiredStaff > capacity))
            {
                gaps.Add(new(r.ShiftId, shift.Name, r.WorkDate, r.ZoneId, zone?.Name ?? "Inactive zone", "Extra coverage unavailable"));
                continue;
            }
            var available = context.Staff.Values.Where(u => u.SpecialtyId == r.SpecialtyId
                && planner.PersonChecks(context, u.FullName, u.UserId, slot, null).All(c => c.Passed))
                .Select(u => (User: u, Hours: planner.WeeklyHours(context, u.UserId, slot, null)))
                .OrderBy(p => p.Hours).ThenBy(p => p.User.UserId).Take(shortfall).ToArray();
            foreach (var (user, hours) in available)
            {
                var row = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = user.UserId,
                    ShiftId = r.ShiftId, WorkDate = r.WorkDate, Status = ShiftAssignmentStatus.Draft };
                context.Assignments.Add(row);
                context.ZoneRows.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(), ShiftAssignmentId = row.ShiftAssignmentId,
                    ZoneId = r.ZoneId, Status = "ACTIVE", AssignedAt = clock.UtcNow });
                suggestions.Add(new(user.UserId, user.FullName, specialty.Name, shift.ShiftId, shift.Name, r.WorkDate, r.ZoneId, zone.Name, hours, true));
            }
            if (available.Length < shortfall)
                gaps.Add(new(r.ShiftId, shift.Name, r.WorkDate, r.ZoneId, zone.Name, $"Short by {shortfall - available.Length} · {specialty.Name}"));
        }
        var rows = suggestions.ToArray(); var missing = gaps.ToArray();
        return new(week, rows, missing, PlanningFingerprint(new { Week = week, Existing = existing, Requirements = requirements, Assignments = rows, Gaps = missing }));
    }

    private static bool IsCashier(StaffSpecialty specialty) => specialty.Code is "SPC-01" or "CASHIER";

    private static string SuggestionGapReason(IEnumerable<SwapCheckView> checks)
    {
        // Aggregate actual failed checks of Staff who may work in this Zone. A Staff member can fail more than one rule.
        var failed = checks.Where(check => !check.Passed).Select(check => check.Code).ToHashSet();
        (string Code, string Label)[] reasons = [
            ("DAILY_HOURS", "8 h/day limit"), ("WEEKLY_HOURS", "48 h/week limit"),
            ("NO_OVERLAP", "Shift overlap"), ("AVAILABLE", "Staff unavailable")
        ];
        var labels = reasons.Where(reason => failed.Contains(reason.Code)).Select(reason => reason.Label).ToArray();
        return labels.Length > 0 ? string.Join("; ", labels) : "Scheduling conflict";
    }

    public async Task<WorkShiftPeriodPreview> PreviewWorkShiftPeriod(WorkShiftPeriodRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        return await BuildWorkShiftPeriod(request, ct);
    }

    public async Task<WorkShiftPeriodResult> ApplyWorkShiftPeriod(ApplyWorkShiftPeriodRequest request, CancellationToken ct)
    {
        UseCase.Manager(current);
        await schema.Require(ct);
        return await store.Transaction(async () =>
        {
            var preview = await BuildWorkShiftPeriod(request.Period, ct);
            RequirePlanningFingerprint(request.ExpectedFingerprint, preview.Fingerprint);
            var source = await SourceWorkShifts(request.Period.SourceWeekStart, ct);
            var weeks = preview.Weeks.Where(w => w.Action == "CREATE").ToArray();
            foreach (var week in weeks)
                foreach (var shift in source)
                    await store.Add(new Shift
                    {
                        ShiftId = Guid.NewGuid(), SupermarketId = shift.SupermarketId, WeekStart = week.WeekStart,
                        Name = shift.Name, StartTime = shift.StartTime, EndTime = shift.EndTime, Status = WorkShiftStatus.Active
                    }, ct);
            return new WorkShiftPeriodResult(weeks.Length, weeks.Length * source.Count, preview.Weeks.Length - weeks.Length);
        }, ct);
    }

    private async Task<WorkShiftPeriodPreview> BuildWorkShiftPeriod(WorkShiftPeriodRequest request, CancellationToken ct)
    {
        var (from, to) = WorkShiftPeriod(request);
        var source = await SourceWorkShifts(request.SourceWeekStart, ct);
        var start = ShiftRules.WeekStart(from);
        var end = ShiftRules.WeekStart(to);
        var existing = await store.List<Shift>(s => s.WeekStart >= start && s.WeekStart <= end, ct);
        var currentWeek = ShiftRules.WeekStart(calendar.Today(clock.UtcNow));
        var weeks = new List<WorkShiftPeriodWeek>();
        for (var week = start; week <= end; week = week.AddDays(7))
        {
            var reason = week < currentWeek ? "Week has ended"
                : week == request.SourceWeekStart ? "Source week"
                : existing.Any(s => s.WeekStart == week) ? "Already has Work Shifts" : null;
            weeks.Add(new(week, reason is null ? "CREATE" : "SKIP", reason));
        }
        var shifts = source.Select(s => WorkShift(s, false)).ToArray();
        var fingerprint = PlanningFingerprint(new
        {
            Request = request, Source = shifts, Weeks = weeks,
            Existing = existing.OrderBy(s => s.ShiftId).Select(s => new { s.ShiftId, s.WeekStart, s.Name, s.StartTime, s.EndTime, s.Status })
        });
        return new(from, to, shifts, weeks.ToArray(), fingerprint);
    }

    private async Task<List<Shift>> SourceWorkShifts(DateOnly week, CancellationToken ct)
    {
        ShiftRules.Monday(week);
        var source = (await store.List<Shift>(s => s.WeekStart == week && s.Status == WorkShiftStatus.Active, ct))
            .OrderBy(s => s.StartTime).ThenBy(s => s.ShiftId).ToList();
        if (source.Count == 0)
            throw new ApplicationException("SOURCE_WEEK_EMPTY", "Choose a source week with active Work Shifts.", 422);
        foreach (var shift in source)
        {
            ShiftRules.WorkShift(shift.Name, shift.StartTime, shift.EndTime);
            if (source.Any(other => other.ShiftId != shift.ShiftId && other.SupermarketId == shift.SupermarketId
                && ShiftRules.Overlaps(shift.StartTime, shift.EndTime, other.StartTime, other.EndTime)))
                throw new ApplicationException("OVERLAPPING_WORK_SHIFT_TIME", "Correct overlapping Work Shifts in the source week before copying.");
        }
        return source;
    }

    private static (DateOnly From, DateOnly To) WorkShiftPeriod(WorkShiftPeriodRequest request)
    {
        Rules.Require(request.Year is >= 1 and <= 9998 &&
            (request.Kind == "MONTH" && request.Period is >= 1 and <= 12 || request.Kind == "QUARTER" && request.Period is >= 1 and <= 4),
            "INVALID_PERIOD", "Choose a valid month or quarter and year.");
        var from = new DateOnly(request.Year, request.Kind == "MONTH" ? request.Period : (request.Period - 1) * 3 + 1, 1);
        return (from, from.AddMonths(request.Kind == "MONTH" ? 1 : 3).AddDays(-1));
    }

    private static string PlanningFingerprint<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static void RequirePlanningFingerprint(string? expected, string actual)
    {
        if (string.IsNullOrWhiteSpace(expected) || expected != actual)
            throw new ApplicationException("PLANNING_PREVIEW_CHANGED", "Planning data changed. Generate a new preview before applying.");
    }
}
