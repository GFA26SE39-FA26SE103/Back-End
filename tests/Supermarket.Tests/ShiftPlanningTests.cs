using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;
namespace Supermarket.Tests;

public sealed class ShiftPlanningTests
{
    // Monday 19/10/2026 10:00 store time (UTC+7).
    private static readonly DateTime Now = new(2026, 10, 19, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Monday = new(2026, 10, 19), Wed = new(2026, 10, 21), Thu = new(2026, 10, 22);

    [Fact]
    public async Task WorkShiftsAreWeeklyAndKeepTheirTimesWhileInUse()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan");
        var plan = w.Planning(manager);

        Assert.Equal("INVALID_SHIFT_LENGTH", (await Assert.ThrowsAsync<DomainException>(() => plan.CreateWorkShift(new(Monday, "Odd", new(6, 0), new(11, 0)), default))).Code);
        var night = await plan.CreateWorkShift(new(Monday, "Night", new(22, 0), new(2, 0)), default);
        Assert.Equal((Monday, 4.0, WorkShiftStatus.Active, false), (night.WeekStart, night.Hours, night.Status, night.InUse));
        Assert.Equal("DUPLICATE", (await Assert.ThrowsAsync<AppError>(() => plan.CreateWorkShift(new(Monday, "Night", new(18, 0), new(22, 0)), default))).Code);
        Assert.Equal("INVALID_WEEK_START", (await Assert.ThrowsAsync<DomainException>(() => plan.CreateWorkShift(new(Wed, "Wrong week", new(6, 0), new(10, 0)), default))).Code);

        var an = w.Staff("An");
        var wrongWeek = await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(an, w.Morning.ShiftId, Monday.AddDays(7), [w.Checkout.ZoneId]), default));
        Assert.Equal(("WORK_SHIFT_WEEK_MISMATCH", 422), (wrongWeek.Code, wrongWeek.Status));
        await plan.Assign(new(an, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        Assert.Equal("SHIFT_IN_USE", (await Assert.ThrowsAsync<AppError>(() => plan.UpdateWorkShift(w.Morning.ShiftId, new(null, new(7, 0), new(11, 0), null), default))).Code);
        var renamed = await plan.UpdateWorkShift(w.Morning.ShiftId, new("Morning A", null, null, WorkShiftStatus.Inactive), default);
        Assert.Equal(("Morning A", WorkShiftStatus.Inactive, true), (renamed.Name, renamed.Status, renamed.InUse));
        Assert.Equal("SHIFT_INACTIVE", (await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(w.Staff("Binh"), w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default))).Code);
    }

    [Fact]
    public async Task ReactivatingAWorkShiftWithTheSameHoursAsItsReplacementReturnsConflict()
    {
        var world = new World();
        await using var root = new SetupOverviewTests.Factory(world.Store);
        await using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IShiftSwapSchema>();
            services.AddSingleton<IShiftSwapSchema>(new SwapSchema());
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Role", "MANAGER");
        var request = new CreateWorkShiftRequest(Monday, "Original", new(0, 0), new(4, 0));
        using var created = await client.PostAsJsonAsync("/api/shifts", request);
        created.EnsureSuccessStatusCode();
        var original = (await created.Content.ReadFromJsonAsync<WorkShiftView>())!;
        using var deactivated = await client.PatchAsJsonAsync($"/api/shifts/{original.ShiftId}", new UpdateWorkShiftRequest(null, null, null, WorkShiftStatus.Inactive));
        deactivated.EnsureSuccessStatusCode();
        using var replacement = await client.PostAsJsonAsync("/api/shifts", request with { Name = "Replacement" });
        replacement.EnsureSuccessStatusCode();

        using var conflict = await client.PatchAsJsonAsync($"/api/shifts/{original.ShiftId}", new UpdateWorkShiftRequest(null, null, null, WorkShiftStatus.Active));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var problem = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
        Assert.Equal("DUPLICATE_WORK_SHIFT_TIME", problem.RootElement.GetProperty("code").GetString());
        Assert.Contains("Replacement", problem.RootElement.GetProperty("detail").GetString());
        var rows = await client.GetFromJsonAsync<WorkShiftView[]>($"/api/shifts?weekStart={Monday:yyyy-MM-dd}");
        Assert.Equal(WorkShiftStatus.Inactive, Assert.Single(rows!, row => row.ShiftId == original.ShiftId).Status);
    }

    [Fact]
    public async Task CreatingEditingAndReactivatingRejectOverlapAndAllowTouchingEndpoints()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        var night = await plan.CreateWorkShift(new(Monday, "Night", new(22, 0), new(2, 0)), default);
        var conflict = await Assert.ThrowsAsync<AppError>(() => plan.CreateWorkShift(new(Monday, "Overlap midnight", new(0, 0), new(4, 0)), default));
        Assert.Equal("OVERLAPPING_WORK_SHIFT_TIME", conflict.Code);
        var adjacent = await plan.CreateWorkShift(new(Monday, "After night", new(2, 0), new(6, 0)), default);
        Assert.Equal("OVERLAPPING_WORK_SHIFT_TIME", (await Assert.ThrowsAsync<AppError>(() => plan.UpdateWorkShift(adjacent.ShiftId, new(null, new(1, 0), new(5, 0), null), default))).Code);
        await plan.UpdateWorkShift(adjacent.ShiftId, new(null, null, null, WorkShiftStatus.Inactive), default);
        await plan.CreateWorkShift(new(Monday, "Replacement", new(2, 0), new(6, 0)), default);
        Assert.Equal("DUPLICATE_WORK_SHIFT_TIME", (await Assert.ThrowsAsync<AppError>(() => plan.UpdateWorkShift(adjacent.ShiftId, new(null, null, null, WorkShiftStatus.Active), default))).Code);
        Assert.Equal(night.StartTime, (await plan.CreateWorkShift(new(Monday.AddDays(7), "Night", new(22, 0), new(2, 0)), default)).StartTime);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public async Task CopyWeekRejectsExistingOverlapsWithoutCreatingAnyShifts(int startHour)
    {
        var world = new World();
        var plan = world.Planning(world.User("MANAGER", "Lan"));
        var nextMonday = Monday.AddDays(7);
        var duplicate = new Shift
        {
            ShiftId = Guid.NewGuid(), SupermarketId = world.Morning.SupermarketId, WeekStart = Monday, Name = "Legacy duplicate",
            StartTime = new(startHour, 0), EndTime = new(startHour + 4, 0), Status = WorkShiftStatus.Active
        };
        world.Store.Values.Add(duplicate);
        var conflict = await Assert.ThrowsAsync<AppError>(() => plan.CopyWorkShiftWeek(new(Monday, nextMonday), default));
        Assert.Equal("OVERLAPPING_WORK_SHIFT_TIME", conflict.Code);
        Assert.Empty(await plan.WorkShifts(nextMonday, default));

        await plan.UpdateWorkShift(duplicate.ShiftId, new(null, null, null, WorkShiftStatus.Inactive), default);
        Assert.Equal(2, (await plan.CopyWorkShiftWeek(new(Monday, nextMonday), default)).Length);
    }

    [Fact]
    public async Task ActiveWorkShiftsCanBeCopiedToAnEmptyWeekWithoutAssignments()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var nextMonday = Monday.AddDays(7);

        var copied = await plan.CopyWorkShiftWeek(new(Monday, nextMonday), default);

        Assert.Equal(2, copied.Length);
        Assert.All(copied, shift => Assert.Equal(nextMonday, shift.WeekStart));
        Assert.All(copied, shift => Assert.False(shift.InUse));
        Assert.Equal(new[] { "Evening", "Morning" }, copied.Select(s => s.Name).Order());
        Assert.Equal("TARGET_WEEK_NOT_EMPTY", (await Assert.ThrowsAsync<AppError>(() => plan.CopyWorkShiftWeek(new(Monday, nextMonday), default))).Code);
    }

    [Fact]
    public async Task ManagerOwnsTheZoneMinimumStaffingBaseline()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan");

        var updated = await w.Planning(manager).SetZoneMinimumStaff(w.Checkout.ZoneId, new(1, w.Checkout.UpdatedAt), default);

        Assert.Equal(1, updated.MinStaff);
        Assert.Equal(1, w.Checkout.MinStaff);
        Assert.Equal("INVALID_MIN_STAFF", (await Assert.ThrowsAsync<DomainException>(() =>
            w.Planning(manager).SetZoneMinimumStaff(w.Checkout.ZoneId, new(-1), default))).Code);
        var admin = w.User("ADMIN", "Ad");
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() =>
            w.Planning(admin).SetZoneMinimumStaff(w.Checkout.ZoneId, new(1), default))).Status);
    }

    [Fact]
    public async Task DraftsStayHiddenUntilPublishAndPublishIsBlockedWhileAZoneIsShort()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var an = w.Staff("An"); var binh = w.Staff("Binh");
        var morning = await plan.Assign(new(an, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);

        Assert.Equal(ShiftAssignmentStatus.Draft, morning.Status);
        Assert.Empty(await w.StaffTasks(an).Shifts(Wed, Wed, default));
        var schedule = await plan.Schedule(Wed, Wed, default);
        Assert.Equal((1, 1), (schedule.DraftCount, schedule.GapCount));
        var gap = Assert.Single(schedule.Coverage, c => c.ShiftId == w.Evening.ShiftId);
        Assert.Equal((w.Evening.ShiftId, 0, 1), (gap.ShiftId, gap.Planned, gap.MinStaff));

        var blocked = await Assert.ThrowsAsync<AppError>(() => plan.Publish(new(Wed, Wed), default));
        Assert.Equal("COVERAGE_GAPS", blocked.Code); Assert.Contains("Evening", blocked.Message);
        Assert.Equal(ShiftAssignmentStatus.Draft, (await plan.Schedule(Wed, Wed, default)).Assignments.Single().Status);

        await plan.Assign(new(binh, w.Evening.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        await w.FillCoverage(Wed, manager);
        var result = await plan.Publish(new(Wed, Wed), default);

        Assert.Equal((2, 2), (result.Published, result.Notified));
        var mine = Assert.Single(await w.StaffTasks(an).Shifts(Wed, Wed, default));
        Assert.Equal((ShiftAssignmentStatus.Scheduled, w.Checkout.ZoneId), (mine.Status, mine.Zones.Single().ZoneId));
        Assert.Contains(an, w.Recipients(ShiftPlanning.Published));
        Assert.Contains(binh, w.Recipients(ShiftPlanning.Published));
        Assert.Equal(0, (await plan.Schedule(Wed, Wed, default)).GapCount);
    }

    [Fact]
    public async Task AssignmentRespectsRoleOverlapLeaveWeeklyLimitAndStartedShifts()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var an = w.Staff("An"); var zone = new[] { w.Checkout.ZoneId };

        Assert.Equal("NOT_STAFF", (await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(manager, w.Morning.ShiftId, Wed, zone), default))).Code);
        Assert.Equal("ZONE_REQUIRED", (await Assert.ThrowsAsync<DomainException>(() => plan.Assign(new(an, w.Morning.ShiftId, Wed, []), default))).Code);
        var multipleZones = await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(an, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId, w.Produce.ZoneId]), default));
        Assert.Equal(("MULTIPLE_ZONES_NOT_ALLOWED", 422), (multipleZones.Code, multipleZones.Status));
        Assert.Equal("ZONE_NOT_FOUND", (await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(an, w.Morning.ShiftId, Wed, [Guid.NewGuid()]), default))).Code);
        Assert.Equal("SHIFT_LOCKED", (await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(an, w.Morning.ShiftId, new(2026, 10, 19), zone), default))).Code);

        var assigned = await plan.Assign(new(an, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId, w.Checkout.ZoneId]), default);
        Assert.Equal(w.Checkout.ZoneId, Assert.Single(assigned.Zones).ZoneId);
        Assert.Equal("ALREADY_ASSIGNED", (await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(an, w.Morning.ShiftId, Wed, zone), default))).Code);
        w.Store.Values.Add(w.Mid);
        var overlap = await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(an, w.Mid.ShiftId, Wed, zone), default));
        Assert.Equal("OVERLAPPING_WORK_SHIFT_TIME", overlap.Code);
        w.Mid.Status = WorkShiftStatus.Inactive;

        var binh = w.Staff("Binh");
        await plan.AddUnavailability(new(binh, w.Local(Thu, 0), w.Local(Thu, 23), "Exam"), default);
        var leave = await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(binh, w.Morning.ShiftId, Thu, zone), default));
        Assert.Contains("unavailable", leave.Message);

        var chi = w.Staff("Chi");
        w.Clock.UtcNow = w.Local(Monday, 5); // Tuesday 06:00 still has more than 24 hours' notice.
        foreach (var day in Enumerable.Range(20, 6))
            foreach (var shift in new[] { w.Morning, w.Evening })
                await plan.Assign(new(chi, shift.ShiftId, new DateOnly(2026, 10, day), zone), default);
        var late = await plan.CreateWorkShift(new(Monday, "Late", new(18, 0), new(22, 0)), default);
        var hours = await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(chi, late.ShiftId, new DateOnly(2026, 10, 25), zone), default));
        Assert.Contains("52/48", hours.Message);
        Assert.Contains("12/8", hours.Message);

        var noSpecialty = w.User("STAFF", "No specialty");
        var options = await plan.StaffOptions(w.Morning.ShiftId, Thu, null, default);
        Assert.Equal(new[] { an, noSpecialty }.Order(), options.Where(o => o.Eligible).Select(o => o.UserId).Order());
        Assert.Contains(options, o => o.UserId == an && o.SpecialtyName == "Checkout" && o.SpecialtyCode == "SPC-01");
        Assert.Contains(options, o => o.UserId == noSpecialty && o.SpecialtyName is null && o.SpecialtyCode is null);
        Assert.Contains(options, o => o.UserId == binh && o.Problems.Any(p => p.Contains("unavailable")));
        Assert.Contains(options, o => o.UserId == chi && o.Problems.Any(p => p.Contains("already on this shift")));
    }

    [Fact]
    public async Task StaffOptionsForPublishedCoverRequireMatchingSpecialties()
    {
        var w = new World();
        var plan = w.Planning(w.User("MANAGER", "Lan"));
        var cashier = w.Staff("Cashier A");
        var replacement = w.Staff("Cashier B");
        var cleaner = w.User("STAFF", "Cleaner A");
        var noSpecialty = w.User("STAFF", "No specialty");
        var cleaning = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-03", Name = "Cleaner" };
        w.Store.Values.Add(cleaning);
        w.Store.Values.OfType<UserAccount>().Single(user => user.UserId == cleaner).SpecialtyId = cleaning.SpecialtyId;
        var assignment = await plan.Assign(new(cashier, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);

        var draftOptions = await plan.StaffOptions(w.Morning.ShiftId, Thu, assignment.ShiftAssignmentId, default);
        Assert.True(draftOptions.Single(option => option.UserId == cleaner).Eligible);

        await plan.Assign(new(replacement, w.Evening.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await w.FillCoverage(Thu, w.Store.Values.OfType<UserAccount>().Single(u => u.FullName == "Lan").UserId);
        await plan.Publish(new(Thu, Thu), default);
        var coverOptions = await plan.StaffOptions(w.Morning.ShiftId, Thu, assignment.ShiftAssignmentId, default);
        Assert.True(coverOptions.Single(option => option.UserId == replacement).Eligible);
        foreach (var userId in new[] { cleaner, noSpecialty })
        {
            var option = coverOptions.Single(option => option.UserId == userId);
            Assert.False(option.Eligible);
            Assert.Contains(option.Problems, problem => problem.Contains("same assigned specialty"));
            Assert.Contains("same assigned specialty", (await Assert.ThrowsAsync<AppError>(() =>
                plan.Update(assignment.ShiftAssignmentId, new(userId, null), default))).Message);
        }
    }

    [Fact]
    public async Task CancelledRowIsReusedAndCancellingAPublishedShiftCancelsItsPendingSwap()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var an = w.Staff("An"); var binh = w.Staff("Binh");
        var a = await plan.Assign(new(an, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await plan.Assign(new(binh, w.Evening.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await w.FillCoverage(Thu, w.Store.Values.OfType<UserAccount>().Single(u => u.FullName == "Lan").UserId);
        await plan.Publish(new(Thu, Thu), default);
        await plan.Assign(new(w.Staff("Extra coverage"), w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await plan.Publish(new(Thu, Thu), default);
        var swap = await w.Swaps(an).Create(new(a.ShiftAssignmentId, SwapType.Cover, binh, null, null, null), default);

        Assert.Equal("SWAP_PENDING", (await Assert.ThrowsAsync<AppError>(() => plan.Update(a.ShiftAssignmentId, new(binh, null), default))).Code);
        var cancelled = await plan.Cancel(a.ShiftAssignmentId, new("Store closed early"), default);

        Assert.Equal(ShiftAssignmentStatus.Cancelled, cancelled.Status);
        Assert.Equal(SwapStatus.Cancelled, (await w.Swaps(an).Get(swap.SwapRequestId, default)).Status);
        Assert.Contains(an, w.Recipients(ShiftPlanning.Removed));
        Assert.DoesNotContain(w.Store.Values.OfType<StaffZoneAssignment>(), z => z.ShiftAssignmentId == a.ShiftAssignmentId && z.UnassignedAt == null);
        Assert.DoesNotContain(await w.StaffTasks(an).Shifts(Thu, Thu, default), s => s.Status != ShiftAssignmentStatus.Cancelled);

        var again = await plan.Assign(new(an, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        Assert.Equal((a.ShiftAssignmentId, ShiftAssignmentStatus.Draft), (again.ShiftAssignmentId, again.Status));
    }

    [Fact]
    public async Task CashiersCanOnlyBePlacedInCheckout()
    {
        var w = new World();
        var plan = w.Planning(w.User("MANAGER", "Lan"));
        w.Produce.Status = "ACTIVE";
        w.Produce.ZoneType = "STORE_AISLE";
        var cashier = w.Staff("Cashier");
        var other = w.User("STAFF", "Other");
        var rejected = await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(cashier, w.Morning.ShiftId, Thu, [w.Produce.ZoneId]), default));
        Assert.Equal(("CASHIER_CHECKOUT_ONLY", 422), (rejected.Code, rejected.Status));
        var checkout = await plan.Assign(new(cashier, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        Assert.True(checkout.CheckoutOnly);
        Assert.Equal("CASHIER_CHECKOUT_ONLY", (await Assert.ThrowsAsync<AppError>(() =>
            plan.Update(checkout.ShiftAssignmentId, new(null, [w.Produce.ZoneId]), default))).Code);
        var aisle = await plan.Assign(new(other, w.Evening.ShiftId, Thu, [w.Produce.ZoneId]), default);
        Assert.Equal("CASHIER_CHECKOUT_ONLY", (await Assert.ThrowsAsync<AppError>(() =>
            plan.Update(aisle.ShiftAssignmentId, new(cashier, null), default))).Code);
        await w.FillCoverage(Thu, w.Store.Values.OfType<UserAccount>().Single(u => u.FullName == "Lan").UserId);
        w.Checkout.ZoneType = "STORE_AISLE";
        Assert.Equal("CASHIER_CHECKOUT_ONLY", (await Assert.ThrowsAsync<AppError>(() => plan.Publish(new(Thu, Thu), default))).Code);
    }

    [Fact]
    public async Task ReassigningAPublishedShiftNotifiesBothStaffAndTheZoneCanBeReplaced()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var floor = w.Store.Values.OfType<StaffSpecialty>().Single();
        floor.Code = "SPC-02";
        floor.Name = "Floor Staff";
        var an = w.Staff("An"); var binh = w.Staff("Binh"); var chi = w.Staff("Chi");
        var a = await plan.Assign(new(an, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await plan.Assign(new(binh, w.Evening.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await w.FillCoverage(Thu, w.Store.Values.OfType<UserAccount>().Single(u => u.FullName == "Lan").UserId);
        await plan.Publish(new(Thu, Thu), default);

        var multipleZones = await Assert.ThrowsAsync<AppError>(() => plan.Update(a.ShiftAssignmentId, new(chi, [w.Checkout.ZoneId, w.Produce.ZoneId]), default));
        Assert.Equal(("MULTIPLE_ZONES_NOT_ALLOWED", 422), (multipleZones.Code, multipleZones.Status));

        w.Produce.Status = "ACTIVE";
        await w.FillCoverage(Thu, manager);
        await plan.Assign(new(w.Staff("Checkout reserve"), w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await plan.Publish(new(Thu, Thu), default);
        var moved = await plan.Update(a.ShiftAssignmentId, new(chi, [w.Produce.ZoneId]), default);

        Assert.Equal(chi, moved.UserId);
        Assert.Equal(w.Produce.ZoneId, Assert.Single(moved.Zones).ZoneId);
        Assert.DoesNotContain(w.Store.Values.OfType<StaffZoneAssignment>(), z => z.ShiftAssignmentId == a.ShiftAssignmentId && z.ZoneId == w.Checkout.ZoneId && z.UnassignedAt == null);
        Assert.Equal(new[] { an }, w.Recipients(ShiftPlanning.Removed));
        Assert.Equal(new[] { chi }, w.Recipients(ShiftPlanning.Changed));
        Assert.Empty(await w.StaffTasks(an).Shifts(Thu, Thu, default));
        Assert.Single(await w.StaffTasks(chi).Shifts(Thu, Thu, default));
    }

    [Fact]
    public async Task LeaveCannotOverlapExistingShiftsAndCanBeRemoved()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var an = w.Staff("An");
        await plan.Assign(new(an, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);

        var clash = await Assert.ThrowsAsync<AppError>(() => plan.AddUnavailability(new(an, w.Local(Wed, 0), w.Local(Wed, 12), null), default));
        Assert.Equal("LEAVE_CONFLICTS_SCHEDULE", clash.Code);
        var leave = await plan.AddUnavailability(new(an, w.Local(Thu, 0), w.Local(Thu, 23), "Family"), default);
        Assert.Equal(("An", "Family"), (leave.FullName, leave.Note));
        Assert.Single(await plan.Unavailability(Thu, Thu, an, default));

        await plan.RemoveUnavailability(leave.UnavailabilityId, default);
        Assert.Empty(await plan.Unavailability(Thu, Thu, an, default));
        await plan.Assign(new(an, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
    }

    [Fact]
    public async Task OnlyTheManagerPlansWhileOperationalRolesCanReadTheSchedule()
    {
        var w = new World(); var an = w.Staff("An"); var op = w.User("OPERATOR", "Op"); var admin = w.User("ADMIN", "Ad");
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => w.Planning(op).Assign(new(an, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => w.Planning(admin).Publish(new(Wed, Wed), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => w.Planning(an).Schedule(null, null, default))).Status);
        var week = await w.Planning(op).Schedule(null, null, default);
        Assert.Equal((new DateOnly(2026, 10, 19), new DateOnly(2026, 10, 25)), (week.From, week.To));
        Assert.Equal(2, (await w.Planning(admin).WorkShifts(null, default)).Length);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(8)]
    public async Task OnlyFourHourTemplatesCanBeCreated(int hours)
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        Assert.Equal("INVALID_SHIFT_LENGTH", (await Assert.ThrowsAsync<DomainException>(() =>
            plan.CreateWorkShift(new(Monday, "Invalid", new(0, 0), new(hours, 0)), default))).Code);
    }

    [Fact]
    public async Task OvernightHoursCountAgainstTheActualCalendarDay()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan")); var a = w.Staff("An");
        await plan.UpdateWorkShift(w.Morning.ShiftId, new(null, new(3, 0), new(7, 0), null), default);
        await plan.UpdateWorkShift(w.Evening.ShiftId, new(null, new(7, 0), new(11, 0), null), default);
        var night = await plan.CreateWorkShift(new(Monday, "Night", new(23, 0), new(3, 0)), default);
        await plan.Assign(new(a, night.ShiftId, Wed.AddDays(-1), [w.Checkout.ZoneId]), default);
        await plan.Assign(new(a, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        var error = await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(a, w.Evening.ShiftId, Wed, [w.Checkout.ZoneId]), default));
        Assert.Contains("11/8", error.Message);
        Assert.False((await plan.StaffOptions(w.Evening.ShiftId, Wed, null, default)).Single(x => x.UserId == a).Eligible);
    }

    [Fact]
    public async Task PublishRechecksDailyHoursAndPublishedCancellationPreservesCoverage()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager); var a = w.Staff("An");
        var morning = await plan.Assign(new(a, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        await plan.Assign(new(a, w.Evening.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        var late = await plan.CreateWorkShift(new(Monday, "Late", new(18, 0), new(22, 0)), default);
        var seeded = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = a, ShiftId = late.ShiftId, WorkDate = Wed, Status = ShiftAssignmentStatus.Draft };
        w.Store.Values.Add(seeded);
        w.Store.Values.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(), ShiftAssignmentId = seeded.ShiftAssignmentId, ZoneId = w.Checkout.ZoneId });
        await w.FillCoverage(Wed, manager);
        var error = await Assert.ThrowsAsync<AppError>(() => plan.Publish(new(Wed, Wed), default));
        Assert.Contains("12/8", error.Message);
        Assert.All(w.Store.Values.OfType<ShiftAssignment>(), x => Assert.Equal(ShiftAssignmentStatus.Draft, x.Status));
        await plan.Cancel(seeded.ShiftAssignmentId, new(null), default);
        await w.FillCoverage(Wed, manager);
        await plan.Publish(new(Wed, Wed), default);
        Assert.Equal("COVERAGE_GAPS", (await Assert.ThrowsAsync<AppError>(() => plan.Cancel(morning.ShiftAssignmentId, new(null), default))).Code);
        Assert.Equal(ShiftAssignmentStatus.Scheduled, w.Store.Values.OfType<ShiftAssignment>().Single(x => x.ShiftAssignmentId == morning.ShiftAssignmentId).Status);
    }

    [Fact]
    public async Task PublishedScheduleSwapAndManagerCoverRunInSequence()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var a = w.Staff("An"); var b = w.Staff("Binh"); var c = w.Staff("Chi"); var d = w.Staff("Dung");
        var middle = await plan.CreateWorkShift(new(Monday, "Midday", new(10, 0), new(14, 0)), default);
        var first = await plan.Assign(new(a, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        var cover = await plan.Assign(new(a, middle.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await plan.Assign(new(b, middle.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        var last = await plan.Assign(new(b, w.Evening.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await plan.Assign(new(c, w.Morning.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        await plan.Assign(new(c, w.Evening.ShiftId, Thu, [w.Checkout.ZoneId]), default);
        Assert.Equal(6, (await plan.Publish(new(Thu, Thu), default)).Published);
        Assert.Equal(new[] { a, b, c }.Order(), w.Recipients(ShiftPlanning.Published).Order());
        var swap = await w.Swaps(a).Create(new(first.ShiftAssignmentId, SwapType.Swap, b, last.ShiftAssignmentId, null, null), default);
        await w.Swaps(b).Respond(swap.SwapRequestId, new(true), default);
        Assert.Equal(SwapStatus.Approved, (await w.Swaps(manager).Approve(swap.SwapRequestId, new("Approved"), default)).Status);
        var help = await w.Swaps(a).RequestManagerHelp(new(cover.ShiftAssignmentId, null, null), default);
        Assert.Null(help.Target);
        await w.Swaps(manager).AssignCover(help.SwapRequestId, new(d, "Cover absence"), default);
        var schedule = await plan.Schedule(Thu, Thu, default);
        Assert.Equal(d, schedule.Assignments.Single(x => x.ShiftAssignmentId == cover.ShiftAssignmentId).UserId);
        Assert.All(schedule.Coverage, x => Assert.Equal((1, 2, false), (x.MinStaff, x.Published, x.BelowMinimum)));
        Assert.Equal(2, w.Store.Values.OfType<ShiftSwapRequest>().Count(x => x.Status == SwapStatus.Approved));
        Assert.Contains(d, w.Recipients(ShiftSwaps.Approved));
    }

    [Fact]
    public async Task RetiredLegacyTemplatesCanBeClearedBeforeCreatingFourHourReplacements()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        w.Morning.EndTime = new(14, 0);
        var assignment = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = w.Staff("An"), ShiftId = w.Morning.ShiftId, WorkDate = Thu };
        w.Store.Values.Add(assignment);
        await plan.UpdateWorkShift(w.Morning.ShiftId, new(null, null, null, WorkShiftStatus.Inactive), default);
        await plan.Cancel(assignment.ShiftAssignmentId, new("Retired template"), default);
        Assert.Equal(ShiftAssignmentStatus.Cancelled, assignment.Status);
        Assert.Equal(4, (await plan.CreateWorkShift(new(Monday, "Replacement", new(6, 0), new(10, 0)), default)).Hours);
    }

    [Fact]
    public async Task PeriodPreviewSkipsExistingWeeksAndCreatesOnlyShiftDefinitions()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        var occupied = new DateOnly(2026, 11, 9);
        await plan.CreateWorkShift(new(occupied, "Existing", new(10, 0), new(14, 0)), default);
        var before = w.Store.Values.Count;
        var request = new WorkShiftPeriodRequest(Monday, "MONTH", 2026, 11);
        var preview = await plan.PreviewWorkShiftPeriod(request, default);
        Assert.Equal(before, w.Store.Values.Count);
        Assert.Equal(new DateOnly(2026, 10, 26), preview.Weeks.First().WeekStart);
        Assert.Equal(new DateOnly(2026, 11, 30), preview.Weeks.Last().WeekStart);
        Assert.Equal("SKIP", Assert.Single(preview.Weeks, x => x.WeekStart == occupied).Action);
        var result = await plan.ApplyWorkShiftPeriod(new(request, preview.Fingerprint), default);
        Assert.Equal((5, 10, 1), (result.CreatedWeeks, result.CreatedShifts, result.SkippedWeeks));
        Assert.Single(await plan.WorkShifts(occupied, default));
        Assert.Empty(w.Store.Values.OfType<ShiftAssignment>());
        Assert.Empty(w.Store.Values.OfType<Notification>());
    }

    [Fact]
    public async Task QuarterPreviewIncludesFullBoundaryWeeksAndRejectsStaleApply()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        var request = new WorkShiftPeriodRequest(Monday, "QUARTER", 2027, 1);
        var preview = await plan.PreviewWorkShiftPeriod(request, default);
        Assert.Equal(new DateOnly(2026, 12, 28), preview.Weeks.First().WeekStart);
        Assert.Equal(new DateOnly(2027, 3, 29), preview.Weeks.Last().WeekStart);
        Assert.Equal(14, preview.Weeks.Length);
        await plan.CreateWorkShift(new(preview.Weeks[0].WeekStart, "Concurrent", new(10, 0), new(14, 0)), default);
        var before = w.Store.Values.OfType<Shift>().Count();
        Assert.Equal("PLANNING_PREVIEW_CHANGED", (await Assert.ThrowsAsync<AppError>(() =>
            plan.ApplyWorkShiftPeriod(new(request, preview.Fingerprint), default))).Code);
        Assert.Equal(before, w.Store.Values.OfType<Shift>().Count());
    }

    [Theory]
    [InlineData("QUARTER", 5)]
    [InlineData("MONTH", 0)]
    [InlineData("YEAR", 1)]
    public async Task PeriodPlanningRejectsInvalidPeriods(string kind, int period)
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        Assert.Equal("INVALID_PERIOD", (await Assert.ThrowsAsync<DomainException>(() =>
            plan.PreviewWorkShiftPeriod(new(Monday, kind, 2027, period), default))).Code);
    }

    [Fact]
    public async Task PeriodPlanningSkipsPastWeeksAndRejectsOverlappingSource()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        var preview = await plan.PreviewWorkShiftPeriod(new(Monday, "MONTH", 2026, 10), default);
        Assert.All(preview.Weeks.Where(x => x.WeekStart < Monday), x => Assert.Equal("Week has ended", x.Reason));
        w.Store.Values.Add(w.Mid);
        Assert.Equal("OVERLAPPING_WORK_SHIFT_TIME", (await Assert.ThrowsAsync<AppError>(() =>
            plan.PreviewWorkShiftPeriod(new(Monday, "MONTH", 2027, 1), default))).Code);
    }

    [Fact]
    public async Task SuggestionsPreserveExistingRowsAndApplyOnlyValidatedDrafts()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        w.Checkout.ZoneType = "CHECKOUT"; w.Produce.Status = "ACTIVE";
        var cashier = w.Staff("Z Cashier"); var otherCashier = w.Staff("Y Cashier");
        var general = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-02", Name = "Floor Staff" };
        w.Store.Values.Add(general);
        foreach (var name in new[] { "A Floor", "B Floor", "C Floor" })
        {
            var id = w.Staff(name);
            w.Store.Values.OfType<UserAccount>().Single(u => u.UserId == id).SpecialtyId = general.SpecialtyId;
        }
        var manual = await plan.Assign(new(otherCashier, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        w.Store.Values.OfType<ShiftAssignment>().Single(a => a.ShiftAssignmentId == manual.ShiftAssignmentId).Status = ShiftAssignmentStatus.Scheduled;
        var before = w.Store.Values.Count;
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.Equal(before, w.Store.Values.Count);
        Assert.Empty(preview.Gaps);
        Assert.DoesNotContain(preview.Assignments, a => a.ShiftId == manual.ShiftId && a.WorkDate == Wed && a.ZoneId == w.Checkout.ZoneId);
        Assert.All(preview.Assignments.Where(a => a.UserId == cashier || a.UserId == otherCashier), a => Assert.Equal(w.Checkout.ZoneId, a.ZoneId));
        Assert.Equal(cashier, preview.Assignments.First(a => a.ZoneId == w.Checkout.ZoneId).UserId);
        var applied = await plan.ApplyAssignmentSuggestions(new(Monday, preview.Fingerprint), default);
        Assert.Equal(preview.Assignments.Length, applied.Created);
        var schedule = await plan.Schedule(Monday, Monday.AddDays(6), default);
        Assert.Equal(otherCashier, schedule.Assignments.Single(a => a.ShiftAssignmentId == manual.ShiftAssignmentId).UserId);
        Assert.Equal("SCHEDULED", schedule.Assignments.Single(a => a.ShiftAssignmentId == manual.ShiftAssignmentId).Status);
        Assert.All(schedule.Assignments.Where(a => a.ShiftAssignmentId != manual.ShiftAssignmentId), a => Assert.Equal("DRAFT", a.Status));
        Assert.All(schedule.Assignments.GroupBy(a => (a.UserId, a.WorkDate)), group => Assert.True(group.Sum(a => (a.EndsAt - a.StartsAt).TotalHours) <= 8));
        Assert.All(schedule.Assignments.GroupBy(a => a.UserId), group => Assert.True(group.Sum(a => (a.EndsAt - a.StartsAt).TotalHours) <= 48));
        Assert.Empty(w.Store.Values.OfType<Notification>());
        Assert.Empty(await w.StaffTasks(cashier).Shifts(Monday, Monday.AddDays(6), default));
        Assert.Equal("PLANNING_PREVIEW_CHANGED", (await Assert.ThrowsAsync<AppError>(() =>
            plan.ApplyAssignmentSuggestions(new(Monday, preview.Fingerprint), default))).Code);
    }

    [Fact]
    public async Task SuggestionsAllowOtherSpecialtiesInCheckoutButKeepCashiersOutOfOtherZones()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        w.Checkout.ZoneType = "CHECKOUT"; w.Produce.Status = "ACTIVE";
        var cashier = w.Staff("Cashier");
        var general = w.Staff("Floor");
        var specialty = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-02", Name = "Floor Staff" };
        w.Store.Values.Add(specialty);
        w.Store.Values.OfType<UserAccount>().Single(u => u.UserId == general).SpecialtyId = specialty.SpecialtyId;
        // The Cashier is unavailable for all upcoming shifts. The Floor Staff may still cover Checkout.
        w.Store.Values.Add(new StaffUnavailability { UnavailabilityId = Guid.NewGuid(), UserId = cashier,
            StartAt = Now, EndAt = w.Local(Monday.AddDays(7), 0) });
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.Contains(preview.Assignments, a => a.UserId == general && a.ZoneId == w.Checkout.ZoneId);
        Assert.DoesNotContain(preview.Assignments, a => a.UserId == cashier);
        Assert.NotEmpty(preview.Gaps);
        Assert.True(preview.Assignments.Sum(a => 4) <= 48);
    }

    [Fact]
    public async Task SuggestionsAreDeterministicAndRecheckAvailabilityBeforeApplying()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        w.Checkout.ZoneType = "CHECKOUT";
        var cashier = w.Staff("An");
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.Equal(preview.Fingerprint, (await plan.SuggestAssignments(new(Monday), default)).Fingerprint);
        Assert.All(preview.Assignments, a => Assert.True(w.Local(a.WorkDate, a.ShiftName == "Morning" ? 6 : 14) > Now));
        w.Store.Values.Add(new StaffUnavailability { UnavailabilityId = Guid.NewGuid(), UserId = cashier, StartAt = Now, EndAt = Now.AddDays(10) });
        Assert.Equal("PLANNING_PREVIEW_CHANGED", (await Assert.ThrowsAsync<AppError>(() =>
            plan.ApplyAssignmentSuggestions(new(Monday, preview.Fingerprint), default))).Code);
        Assert.Empty(w.Store.Values.OfType<ShiftAssignment>());
    }

    [Fact]
    public async Task OnlyManagersCanPreviewOrApplyPlanningTools()
    {
        var w = new World(); var plan = w.Planning(w.User("OPERATOR", "Operator"));
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => plan.SuggestAssignments(new(Monday), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => plan.ApplyAssignmentSuggestions(new(Monday, "x"), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => plan.PreviewWorkShiftPeriod(new(Monday, "MONTH", 2027, 1), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => plan.ApplyWorkShiftPeriod(new(new(Monday, "MONTH", 2027, 1), "x"), default))).Status);
    }

    [Fact]
    public async Task ApplyingSuggestionsReusesCancelledAssignmentKeys()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        w.Checkout.ZoneType = "CHECKOUT";
        var cashier = w.Staff("An");
        var cancelled = await plan.Assign(new(cashier, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        await plan.Cancel(cancelled.ShiftAssignmentId, new(null), default);
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.Contains(preview.Assignments, a => a.UserId == cashier && a.ShiftId == w.Morning.ShiftId && a.WorkDate == Wed);
        await plan.ApplyAssignmentSuggestions(new(Monday, preview.Fingerprint), default);
        var row = Assert.Single(w.Store.Values.OfType<ShiftAssignment>(), a => a.UserId == cashier && a.ShiftId == w.Morning.ShiftId && a.WorkDate == Wed);
        Assert.Equal(cancelled.ShiftAssignmentId, row.ShiftAssignmentId);
        Assert.Equal("DRAFT", row.Status);
        Assert.Single(w.Store.Values.OfType<StaffZoneAssignment>(), z => z.ShiftAssignmentId == row.ShiftAssignmentId && z.UnassignedAt == null && z.Status == "ACTIVE");
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public async Task AssignmentAndOptionsCloseAtThe24HourCutoff(int secondsFromCutoff, bool allowed)
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var staff = w.Staff("An"); var plan = w.Planning(manager);
        w.Clock.UtcNow = w.Local(Wed, 6).AddHours(-24).AddSeconds(secondsFromCutoff);
        if (allowed)
        {
            Assert.Contains(await plan.StaffOptions(w.Morning.ShiftId, Wed, null, default), o => o.UserId == staff && o.Eligible);
            Assert.True((await plan.Assign(new(staff, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default)).Editable);
        }
        else
        {
            Assert.Equal("SCHEDULE_DEADLINE", (await Assert.ThrowsAsync<AppError>(() => plan.Assign(new(staff, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default))).Code);
            Assert.Equal("SCHEDULE_DEADLINE", (await Assert.ThrowsAsync<AppError>(() => plan.StaffOptions(w.Morning.ShiftId, Wed, null, default))).Code);
            Assert.Empty(w.Store.Values.OfType<ShiftAssignment>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DraftAndPublishedAssignmentsCannotBeEditedOrRemovedAtTheCutoff(bool published)
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var staff = w.Staff("An"); var other = w.Staff("Binh"); var plan = w.Planning(manager);
        var assignment = await plan.Assign(new(staff, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        var row = w.Store.Values.OfType<ShiftAssignment>().Single();
        if (published) row.Status = ShiftAssignmentStatus.Scheduled;
        w.Clock.UtcNow = w.Local(Wed, 6).AddHours(-24);
        Assert.False(Assert.Single((await plan.Schedule(Wed, Wed, default)).Assignments).Editable);
        Assert.Equal("SCHEDULE_DEADLINE", (await Assert.ThrowsAsync<AppError>(() => plan.Update(assignment.ShiftAssignmentId, new(other, null), default))).Code);
        Assert.Equal("SCHEDULE_DEADLINE", (await Assert.ThrowsAsync<AppError>(() => plan.Cancel(assignment.ShiftAssignmentId, new(null), default))).Code);
        Assert.Equal(staff, row.UserId);
        Assert.Equal(published ? ShiftAssignmentStatus.Scheduled : ShiftAssignmentStatus.Draft, row.Status);
        Assert.Empty(w.Recipients(ShiftPlanning.Changed));
    }

    [Fact]
    public async Task PublishRechecksCutoffAtomicallyAndIgnoresAlreadyPublishedShiftsForTheDeadline()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        await w.FillCoverage(Wed, manager); await w.FillCoverage(Thu, manager);
        w.Clock.UtcNow = w.Local(Wed, 6).AddHours(-24);
        Assert.Equal("SCHEDULE_DEADLINE", (await Assert.ThrowsAsync<AppError>(() => plan.Publish(new(Wed, Thu), default))).Code);
        Assert.All(w.Store.Values.OfType<ShiftAssignment>(), a => Assert.Equal(ShiftAssignmentStatus.Draft, a.Status));
        Assert.Empty(w.Recipients(ShiftPlanning.Published));
        // A seeded, already-published schedule remains usable; only the new Thursday drafts are published.
        foreach (var row in w.Store.Values.OfType<ShiftAssignment>().Where(a => a.WorkDate == Wed)) row.Status = ShiftAssignmentStatus.Scheduled;
        Assert.Equal(2, (await plan.Publish(new(Wed, Thu), default)).Published);
    }

    [Fact]
    public async Task SuggestionsSkipClosedSlotsAndAnOutdatedPreviewCannotApplyAfterTheCutoff()
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager); w.Staff("An");
        w.Checkout.ZoneType = "CHECKOUT";
        w.Clock.UtcNow = w.Local(Wed, 6).AddHours(-24).AddSeconds(-1);
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.Contains(preview.Assignments, a => a.WorkDate == Wed && a.ShiftId == w.Morning.ShiftId);
        w.Clock.UtcNow = w.Clock.UtcNow.AddSeconds(1);
        Assert.DoesNotContain((await plan.SuggestAssignments(new(Monday), default)).Assignments, a => a.WorkDate == Wed && a.ShiftId == w.Morning.ShiftId);
        Assert.Equal("PLANNING_PREVIEW_CHANGED", (await Assert.ThrowsAsync<AppError>(() => plan.ApplyAssignmentSuggestions(new(Monday, preview.Fingerprint), default))).Code);
        Assert.Empty(w.Store.Values.OfType<ShiftAssignment>());
    }

    [Fact]
    public async Task HttpAssignmentReturnsDeadlineConflictWithoutSavingALateDraft()
    {
        var w = new World(); var staff = w.Staff("An");
        w.Clock.UtcNow = w.Local(Wed, 6).AddHours(-24);
        await using var root = new SetupOverviewTests.Factory(w.Store);
        await using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IShiftSwapSchema>(); services.AddSingleton<IShiftSwapSchema>(new SwapSchema());
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(w.Clock);
        }));
        using var client = factory.CreateClient(); client.DefaultRequestHeaders.Add("X-Test-Role", "MANAGER");
        using var response = await client.PostAsJsonAsync("/api/schedule/assignments", new AssignShiftRequest(staff, w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("SCHEDULE_DEADLINE", error.RootElement.GetProperty("code").GetString());
        Assert.Empty(w.Store.Values.OfType<ShiftAssignment>());
    }

    [Theory]
    [InlineData("DAILY_HOURS", "8 h/day limit")]
    [InlineData("WEEKLY_HOURS", "48 h/week limit")]
    [InlineData("NO_OVERLAP", "Shift overlap")]
    [InlineData("AVAILABLE", "Staff unavailable")]
    public async Task UnfilledSuggestionsReportTheActualSchedulingBlocker(string rule, string expected)
    {
        var w = new World(); var manager = w.User("MANAGER", "Lan"); var plan = w.Planning(manager);
        var staff = w.Staff("An"); w.Checkout.ZoneType = "CHECKOUT";
        var day = rule == "WEEKLY_HOURS" ? Monday.AddDays(6) : Wed;
        void Seed(Shift shift, DateOnly date, Guid zoneId)
        {
            var row = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = staff,
                ShiftId = shift.ShiftId, WorkDate = date, Status = ShiftAssignmentStatus.Scheduled };
            w.Store.Values.Add(row);
            w.Store.Values.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(),
                ShiftAssignmentId = row.ShiftAssignmentId, ZoneId = zoneId, Status = "ACTIVE", AssignedAt = Now });
        }
        switch (rule)
        {
            case "DAILY_HOURS":
                var middle = new Shift { ShiftId = Guid.NewGuid(), SupermarketId = w.Morning.SupermarketId,
                    WeekStart = Monday, Name = "Middle", StartTime = new(10, 0), EndTime = new(14, 0), Status = "ACTIVE" };
                w.Store.Values.Add(middle);
                Seed(w.Morning, day, w.Checkout.ZoneId); Seed(middle, day, w.Checkout.ZoneId);
                break;
            case "WEEKLY_HOURS":
                for (var date = Monday; date < day; date = date.AddDays(1))
                    foreach (var shift in new[] { w.Morning, w.Evening }) Seed(shift, date, w.Checkout.ZoneId);
                break;
            case "NO_OVERLAP":
                w.Produce.Status = "ACTIVE";
                Seed(w.Evening, day, w.Produce.ZoneId);
                break;
            case "AVAILABLE":
                w.Store.Values.Add(new StaffUnavailability { UnavailabilityId = Guid.NewGuid(), UserId = staff,
                    StartAt = w.Local(day, 14), EndAt = w.Local(day, 18), CreatedAt = Now });
                break;
        }
        w.Clock.UtcNow = w.Local(day, 14).AddHours(-24).AddSeconds(-1);
        var before = w.Store.Values.Count;
        var preview = await plan.SuggestAssignments(new(Monday), default);
        var gap = Assert.Single(preview.Gaps, g => g.WorkDate == day && g.ShiftId == w.Evening.ShiftId && g.ZoneId == w.Checkout.ZoneId);
        Assert.Equal(expected, gap.Reason);
        Assert.DoesNotContain(preview.Assignments, a => a.WorkDate == day && a.ShiftId == w.Evening.ShiftId && a.ZoneId == w.Checkout.ZoneId);
        Assert.Equal(before, w.Store.Values.Count);
    }

    [Fact]
    public async Task UnfilledReasonsCombineDifferentBlockersWithoutRepeatingLabels()
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan")); w.Checkout.ZoneType = "CHECKOUT";
        foreach (var name in new[] { "An", "Binh" })
        {
            var staff = w.Staff(name);
            var row = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = staff,
                ShiftId = w.Evening.ShiftId, WorkDate = Wed, Status = ShiftAssignmentStatus.Scheduled };
            w.Produce.Status = "ACTIVE";
            w.Store.Values.Add(row);
            w.Store.Values.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(),
                ShiftAssignmentId = row.ShiftAssignmentId, ZoneId = w.Produce.ZoneId, Status = "ACTIVE", AssignedAt = Now });
            w.Store.Values.Add(new StaffUnavailability { UnavailabilityId = Guid.NewGuid(), UserId = staff,
                StartAt = w.Local(Wed, 14), EndAt = w.Local(Wed, 18), CreatedAt = Now });
        }
        w.Clock.UtcNow = w.Local(Wed, 14).AddHours(-24).AddSeconds(-1);
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.Equal("Shift overlap; Staff unavailable", Assert.Single(preview.Gaps,
            g => g.WorkDate == Wed && g.ShiftId == w.Evening.ShiftId && g.ZoneId == w.Checkout.ZoneId).Reason);
    }

    [Theory]
    [InlineData(false, "No active Staff")]
    [InlineData(true, "Cashiers: Checkout only")]
    public async Task UnfilledReasonsDistinguishNoStaffFromCashierPlacement(bool cashier, string expected)
    {
        var w = new World(); var plan = w.Planning(w.User("MANAGER", "Lan"));
        w.Checkout.ZoneType = "STORE_AISLE";
        if (cashier) w.Staff("Cashier");
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.NotEmpty(preview.Gaps);
        Assert.All(preview.Gaps, g => Assert.Equal(expected, g.Reason));
    }

    [Fact]
    public async Task StaffingProgressTracksPublicationBySlotAndSpecialtyAndLocksFulfilledTargets()
    {
        var w = new World();
        var manager = w.User("MANAGER", "Manager");
        var plan = w.Planning(manager);
        var target = new StaffingRequirement { StaffingRequirementId = Guid.NewGuid(), WorkDate = Wed,
            ShiftId = w.Morning.ShiftId, ZoneId = w.Checkout.ZoneId, RequiredStaff = 2,
            SpecialtyId = w.Store.Values.OfType<StaffSpecialty>().Single().SpecialtyId };
        w.Store.Values.Add(target);
        async Task<StaffingView> Read() => Assert.Single((await plan.Schedule(Monday, Monday.AddDays(6), default)).Requirements!);
        await w.FillCoverage(Wed, manager);
        Assert.Equal("PLANNING", (await Read()).Progress);
        await plan.Publish(new(Wed, Wed), default);
        var empty = await Read();
        Assert.Equal(0, empty.Published);
        Assert.Equal("UNDERSTAFFED", empty.Progress);
        await plan.Assign(new(w.Staff("Alice"), w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        await plan.Publish(new(Wed, Wed), default);
        await plan.Assign(new(w.Staff("Bob"), w.Morning.ShiftId, Wed, [w.Checkout.ZoneId]), default);
        var partial = await Read();
        Assert.Equal(2, partial.Planned);
        Assert.Equal(1, partial.Published);
        Assert.Equal("UNDERSTAFFED", partial.Progress);
        await plan.Publish(new(Wed, Wed), default);
        Assert.Equal("FULFILLED", (await Read()).Progress);
        var id = target.StaffingRequirementId;
        Assert.Equal("STAFFING_FULFILLED", (await Assert.ThrowsAsync<AppError>(() => plan.UpdateStaffing(id, new(1, 2), default))).Code);
        Assert.Equal("STAFFING_FULFILLED", (await Assert.ThrowsAsync<AppError>(() => plan.CancelStaffing(id, default))).Code);
        Assert.Equal(2, (await Read()).RequiredStaff);
    }

    [Fact]
    public async Task ApprovedTotalAddsOnlyTheShortfallAndRechecksPreview()
    {
        var w = new World();
        var plan = w.Planning(w.User("MANAGER", "Manager"));
        w.Staff("Alice"); w.Staff("Bob"); w.Staff("Carol");
        var before = await plan.SuggestAssignments(new(Monday), default);
        var requirement = new StaffingRequirement { StaffingRequirementId = Guid.NewGuid(), WorkDate = Wed,
            ShiftId = w.Morning.ShiftId, ZoneId = w.Checkout.ZoneId, RequiredStaff = 2,
            SpecialtyId = w.Store.Values.OfType<StaffSpecialty>().Single().SpecialtyId };
        w.Store.Values.Add(requirement);
        for (int i = 0; i < 2; i++)
            w.Store.Values.Add(new CheckoutCounter { CheckoutCounterId = Guid.NewGuid(), ZoneId = w.Checkout.ZoneId, IsEnabled = true });
        var id = requirement.StaffingRequirementId;
        await plan.UpdateStaffing(id, new(1, 2), default);
        Assert.DoesNotContain((await plan.SuggestAssignments(new(Monday), default)).Assignments, a => a.Additional);
        await Assert.ThrowsAsync<AppError>(() => plan.UpdateStaffing(id, new(3, 1), default));
        await Assert.ThrowsAsync<AppError>(() => plan.UpdateStaffing(id, new(2, 2), default));
        await plan.UpdateStaffing(id, new(2, 1), default);
        var preview = await plan.SuggestAssignments(new(Monday), default);
        Assert.NotEqual(before.Fingerprint, preview.Fingerprint);
        Assert.Single(preview.Assignments, a => a.Additional);
        Assert.Equal(2, preview.Assignments.Where(a => a.WorkDate == Wed && a.ShiftId == w.Morning.ShiftId).Select(a => a.UserId).Distinct().Count());
        await plan.ApplyAssignmentSuggestions(new(Monday, preview.Fingerprint), default);
        Assert.Empty((await plan.SuggestAssignments(new(Monday), default)).Assignments);
        var target = Assert.Single((await plan.Schedule(Monday, Monday.AddDays(6), default)).Requirements!);
        Assert.Equal(2, target.Planned);
        Assert.Equal(0, target.Published);
        await plan.CancelStaffing(requirement.StaffingRequirementId, default);
        Assert.Equal("CANCELLED", requirement.Status);
        Assert.All(w.Store.Values.OfType<ShiftAssignment>(), a => Assert.Equal("DRAFT", a.Status));
    }

    private sealed class World
    {
        public MonitoringSetupTests.MemoryStore Store { get; } = new();
        public StaffTaskTests.Clock Clock { get; } = new() { UtcNow = Now };
        public StoreCalendar Calendar { get; } = new(StoreCalendar.Zone(null));
        public Shift Morning { get; } = new() { ShiftId = Guid.NewGuid(), WeekStart = Monday, Name = "Morning", StartTime = new(6, 0), EndTime = new(10, 0), Status = "ACTIVE" };
        public Shift Evening { get; } = new() { ShiftId = Guid.NewGuid(), WeekStart = Monday, Name = "Evening", StartTime = new(14, 0), EndTime = new(18, 0), Status = "ACTIVE" };
        public Shift Mid { get; } = new() { ShiftId = Guid.NewGuid(), WeekStart = Monday, Name = "Mid", StartTime = new(8, 0), EndTime = new(12, 0), Status = "ACTIVE" };
        public Zone Checkout { get; } = new() { ZoneId = Guid.NewGuid(), Code = "B", Name = "Zone B · Checkout", ZoneType = "CHECKOUT", MinStaff = 1 };
        public Zone Produce { get; } = new() { ZoneId = Guid.NewGuid(), Code = "C", Name = "Zone C · Produce", MinStaff = 0, Status = "INACTIVE" };
        private readonly SwapPlanner planner;
        private readonly TaskNotifier notifier;
        private readonly Guid specialtyId = Guid.NewGuid();

        public World()
        {
            foreach (var role in new[] { "ADMIN", "OPERATOR", "MANAGER", "STAFF" }) Store.Values.Add(new Role { RoleId = Guid.NewGuid(), Name = role });
            Store.Values.AddRange([new Supermarket.Domain.Supermarket { SupermarketId = Guid.NewGuid(), Name = "Central" }, Morning, Evening, Checkout, Produce,
                new StaffSpecialty { SpecialtyId = specialtyId, Code = "SPC-01", Name = "Checkout" }]);
            Morning.SupermarketId = Evening.SupermarketId = Mid.SupermarketId = Store.Values.OfType<Supermarket.Domain.Supermarket>().Single().SupermarketId;
            planner = new SwapPlanner(Store, Calendar);
            notifier = new TaskNotifier(Store, Clock);
        }
        public async Task FillCoverage(DateOnly day, Guid manager)
        {
            foreach (var shift in Store.Values.OfType<Shift>().Where(s => s.Status == "ACTIVE" && s.WeekStart == ShiftRules.WeekStart(day)).ToArray())
                foreach (var zone in Store.Values.OfType<Zone>().Where(z => z.Status == "ACTIVE").ToArray())
                {
                    var ids = Store.Values.OfType<StaffZoneAssignment>().Where(z => z.ZoneId == zone.ZoneId && z.UnassignedAt == null).Select(z => z.ShiftAssignmentId).ToHashSet();
                    var count = Store.Values.OfType<ShiftAssignment>().Count(a => a.WorkDate == day && a.ShiftId == shift.ShiftId && a.Status != "CANCELLED" && ids.Contains(a.ShiftAssignmentId));
                    for (; count < ShiftRules.MinimumZoneStaff; count++) await Planning(manager).Assign(new(User("STAFF", $"Reserve {Guid.NewGuid()}"), shift.ShiftId, day, [zone.ZoneId]), default);
                }
        }
        public DateTime Local(DateOnly day, int hour) => new DateTime(day.Year, day.Month, day.Day, hour, 0, 0, DateTimeKind.Utc).AddHours(-7);
        public Guid User(string role, string name)
        {
            var user = new UserAccount { UserId = Guid.NewGuid(), RoleId = Store.Values.OfType<Role>().Single(r => r.Name == role).RoleId, FullName = name, Email = $"{name}@test", Status = "ACTIVE" };
            Store.Values.Add(user);
            return user.UserId;
        }
        public Guid Staff(string name)
        {
            var id = User("STAFF", name);
            Store.Values.OfType<UserAccount>().Single(u => u.UserId == id).SpecialtyId = specialtyId;
            return id;
        }
        public Guid[] Recipients(string type)
        {
            var ids = Store.Values.OfType<Notification>().Where(n => n.NotificationType == type).Select(n => n.NotificationId).ToHashSet();
            return Store.Values.OfType<NotificationRecipient>().Where(r => ids.Contains(r.NotificationId)).Select(r => r.UserId).Distinct().ToArray();
        }
        private Current Me(Guid user)
        {
            var account = Store.Values.OfType<UserAccount>().Single(u => u.UserId == user);
            return new(user, Store.Values.OfType<Role>().Single(r => r.RoleId == account.RoleId).Name);
        }
        public ShiftPlanning Planning(Guid user) => new(Store, Me(user), Clock, Calendar, planner, notifier, new SwapSchema());
        public ShiftSwaps Swaps(Guid user) => new(Store, Me(user), Clock, Calendar, planner, notifier, new SwapSchema());
        public StaffTasks StaffTasks(Guid user)
        {
            var roster = new StaffRoster(Store, Calendar);
            var dispatch = new TaskDispatch(Store, roster, notifier, new TaskVerification(Store, Clock, notifier), Clock, new TaskSchema());
            return new(Store, Me(user), Clock, Calendar, roster, dispatch, new TaskViews(Store), new TaskSchema());
        }
    }
    private sealed record Current(Guid UserId, string Role) : ICurrentUser;
    private sealed class SwapSchema : IShiftSwapSchema { public Task<bool> Ready(CancellationToken ct) => Task.FromResult(true); }
    private sealed class TaskSchema : ITaskSchema { public Task<bool> Ready(CancellationToken ct) => Task.FromResult(true); }
}
