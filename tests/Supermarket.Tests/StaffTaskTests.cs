using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;
namespace Supermarket.Tests;

public sealed class StaffTaskTests
{
    // 10:00 store time (UTC+7); the day shift runs 08:00-16:00 local.
    private static readonly DateTime Now = new(2026, 10, 11, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task OperatorManualCatalogGuardsActivePolicyAndIncidentDependencies()
    {
        var w = new World();
        var type = w.Store.Values.OfType<TaskType>().Single();
        var admin = new TaskTypeCatalog(w.Store, new MonitoringSetupTests.User("ADMIN"), w.Clock);
        var policy = new SlaPolicy { PolicyId = Guid.NewGuid(), ProblemDomain = "OPERATIONAL_EVENT", IsEnabled = true };
        w.Store.Values.Add(policy);
        w.Store.Values.Add(new SlaPolicyAction { PolicyId = policy.PolicyId, IsEnabled = true,
            ActionType = "CREATE_OPERATIONAL_TASK", TaskTypeId = type.TaskTypeId, ActionParametersJson = "{}" });
        var change = new TaskTypeWrite(type.Name, null, null, "INACTIVE");
        Assert.Equal("TASK_TYPE_IN_USE", (await Assert.ThrowsAsync<AppError>(() => admin.Update(type.TaskTypeId, change, default))).Code);
        type.Code = "TT-06";
        w.Store.Values.Add(new IncidentType { IncidentTypeId = Guid.NewGuid(), Code = "SPILL_BROKEN_EQUIPMENT", Status = "ACTIVE" });
        Assert.Equal("TASK_TYPE_IN_USE", (await Assert.ThrowsAsync<AppError>(() => admin.Update(type.TaskTypeId, change, default))).Code);
        Assert.Equal("ACTIVE", type.Status);
        var manager = new TaskTypeCatalog(w.Store, new MonitoringSetupTests.User("MANAGER"), w.Clock);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => manager.Create(change, default))).Code);
    }

    [Fact]
    public async Task OperatorManualCustomTypeNeedsSlaAndCannotBeUsedAfterDeactivation()
    {
        var w = new World();
        w.Zone.Status = "ACTIVE";
        var admin = new TaskTypeCatalog(w.Store, new MonitoringSetupTests.User("ADMIN"), w.Clock);
        var op = w.Operator(w.User("OPERATOR", "Operator"));
        var type = await admin.Create(new("Restock", null, null, "ACTIVE"), default);
        Assert.Empty((await op.ManualOptions(default)).TaskTypes);
        w.Store.Values.Add(new SlaPolicy { PolicyId = Guid.NewGuid(), ProblemDomain = "STANDALONE_TASK", TaskTypeId = type.TaskTypeId,
            IsEnabled = true, Version = 1, PriorityCode = "HIGH", ResponseTargetSec = 180,
            ResolutionTargetSec = 1800, OfferTimeoutSec = 45, WarningPercent = 80 });
        Assert.Equal(type.Code, Assert.Single((await op.ManualOptions(default)).TaskTypes).Code);
        var request = new ManualTaskRequest(Guid.NewGuid(), w.Zone.ZoneId, type.Code, "Stock water", null);
        await op.CreateManual(request, default);
        Assert.Equal(TaskVerificationMode.Manual, Assert.Single(w.Store.Values.OfType<WorkTask>()).VerificationMode);
        await admin.Update(type.TaskTypeId, new("Restock shelf", null, null, "INACTIVE"), default);
        Assert.Empty((await op.ManualOptions(default)).TaskTypes);
        await Assert.ThrowsAsync<AppError>(() => op.CreateManual(request with { TaskId = Guid.NewGuid() }, default));
        Assert.Single(w.Store.Values.OfType<WorkTask>());
        await admin.Update(type.TaskTypeId, new("Restock shelf", null, null, "ACTIVE"), default);
        Assert.Single((await op.ManualOptions(default)).TaskTypes);
    }

    [Fact]
    public async Task OperatorManualOptionsOnlyIncludeActiveZonesAndUnambiguousValidPolicies()
    {
        var world = new World();
        world.Zone.Status = "ACTIVE";
        world.OtherZone.Status = "INACTIVE";
        var op = world.Operator(world.User("OPERATOR", "Olivia"));
        var type = world.Store.Values.OfType<TaskType>().Single();
        var policy = new SlaPolicy { PolicyId = Guid.NewGuid(), ProblemDomain = "STANDALONE_TASK", TaskTypeId = type.TaskTypeId,
            Version = 1, PriorityCode = "HIGH", ResponseTargetSec = 180, ResolutionTargetSec = 1800, OfferTimeoutSec = 45, WarningPercent = 80 };
        world.Store.Values.Add(policy);
        Assert.Empty((await op.ManualOptions(default)).TaskTypes);
        policy.IsEnabled = true;
        var options = await op.ManualOptions(default);
        Assert.Equal(world.Zone.ZoneId, Assert.Single(options.Zones).ZoneId);
        var preview = Assert.Single(options.TaskTypes);
        Assert.Equal(("TT-01", "HIGH", 180, 1800), (preview.Code, preview.PriorityCode, preview.ResponseTargetSec, preview.ResolutionTargetSec));
        type.Code = "TT-12";
        Assert.Empty((await op.ManualOptions(default)).TaskTypes);
        type.Code = "TT-01";
        policy.ResponseTargetSec = 0;
        Assert.Empty((await op.ManualOptions(default)).TaskTypes);
        policy.ResponseTargetSec = 180;
        world.Store.Values.Add(new SlaPolicy { PolicyId = Guid.NewGuid(), ProblemDomain = policy.ProblemDomain, TaskTypeId = type.TaskTypeId, IsEnabled = true });
        Assert.Empty((await op.ManualOptions(default)).TaskTypes);
        Assert.Empty(world.Store.Values.OfType<WorkTask>());
        var staff = world.Operator(world.User("STAFF", "An"));
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => staff.ManualOptions(default))).Code);
    }

    [Fact]
    public async Task OperatorManualTaskUsesTaskTypePolicyAndRetryDoesNotDuplicate()
    {
        var world = new World();
        world.Zone.Status = "ACTIVE";
        var staff = world.Staff("An", checkedIn: true);
        var operatorId = world.User("OPERATOR", "Olivia");
        var type = world.Store.Values.OfType<TaskType>().Single(item => item.Code == "TT-01");
        var policy = new SlaPolicy { PolicyId = Guid.NewGuid(), ProblemDomain = "STANDALONE_TASK", TaskTypeId = type.TaskTypeId,
            IsEnabled = true, Version = 1, PriorityCode = "HIGH", ResponseTargetSec = 180,
            ResolutionTargetSec = 1800, OfferTimeoutSec = 45, WarningPercent = 80 };
        world.Store.Values.Add(policy);
        var request = new ManualTaskRequest(Guid.NewGuid(), world.Zone.ZoneId, "TT-01", "Open counter", "Checkout busy");
        var first = await world.Operator(operatorId).CreateManual(request, default);
        var retry = await world.Operator(operatorId).CreateManual(request, default);
        var task = Assert.Single(world.Store.Values.OfType<WorkTask>());
        Assert.Equal(task.TaskId, retry.TaskId);
        var created = Assert.Single(world.Notifications(task, TaskNotifier.Created));
        Assert.Equal([operatorId], world.Recipients(created));
        Assert.Equal(TaskOrigin.Manual, task.OriginType);
        Assert.Equal(policy.PolicyId, task.SlaPolicyId);
        Assert.Equal("HIGH", first.SlaPriorityCode);
        Assert.Equal(Now.AddSeconds(180), task.ResponseDeadlineAt);
        Assert.Equal(staff, Assert.Single(world.Store.Values.OfType<TaskOffer>()).StaffUserId);
    }

    [Fact]
    public async Task EventWithAutomaticTaskPolicyOffersOnlyEligibleZoneStaff()
    {
        var w = new World();
        var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true);
        var otherZone = w.Staff("Chi", checkedIn: true, zone: w.OtherZone);
        var notCheckedIn = w.Staff("Dung", checkedIn: false);
        var busy = w.Staff("Em", checkedIn: true); w.ActiveTasks(busy, 2);
        var wrongSpecialty = w.Staff("Giang", checkedIn: true);
        w.Store.Values.OfType<UserAccount>().Single(u => u.UserId == wrongSpecialty).SpecialtyId = Guid.NewGuid();
        w.Policy();

        var ev = await w.Raise("CRITICAL");

        var task = Assert.Single(w.Tasks, t => t.EventId == ev.EventId);
        Assert.Equal((WorkTaskStatus.Offered, TaskOrigin.OperationalEvent, "MEDIUM", w.Zone.ZoneId), (task.Status, task.OriginType, task.Priority, task.ZoneId));
        Assert.Equal((TaskVerificationMode.Auto, TaskVerificationMethod.OperationalMetric), (task.VerificationMode, task.VerificationMethod));
        Assert.Equal("Clear the queue", task.Title); Assert.Equal("Open one more counter", task.Description);
        Assert.Equal(new[] { a, b }.Order(), w.Offers(task).Select(o => o.StaffUserId).Order());
        Assert.DoesNotContain(w.Offers(task), o => o.StaffUserId == otherZone || o.StaffUserId == notCheckedIn || o.StaffUserId == busy || o.StaffUserId == wrongSpecialty);
        var round = Assert.Single(w.Notifications(task, TaskNotifier.Offer));
        Assert.Equal(new[] { a, b }.Order(), w.Recipients(round).Order());
    }

    [Fact]
    public async Task AdminChoosesWhichSpecialtiesTakeATaskTypeAndDispatchFollowsIt()
    {
        var w = new World();
        var cashier = w.Staff("An", checkedIn: true);
        var janitor = w.Staff("Binh", checkedIn: true);
        var operatorId = w.User("OPERATOR", "Op");
        var janitorSpecialty = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-03", Name = "Janitor" };
        w.Store.Values.Add(janitorSpecialty);
        w.Store.Values.OfType<UserAccount>().Single(u => u.UserId == janitor).SpecialtyId = janitorSpecialty.SpecialtyId;
        var taskType = w.Store.Values.OfType<TaskType>().Single();
        var admin = new TaskTypeSpecialtyRules(w.Store, new MonitoringSetupTests.User("ADMIN"), w.Clock);

        var before = Assert.Single(await admin.List(default));
        Assert.False(before.AnySpecialty);
        Assert.Equal(new[] { taskType.RequiredSpecialtyId!.Value }, before.SpecialtyIds);

        // Replace the cashier specialty with the janitor one: only the janitor is offered the task.
        var saved = await admin.Save(taskType.TaskTypeId, new(false, [janitorSpecialty.SpecialtyId]), default);
        Assert.Equal((false, false), (saved.UsesDefault, saved.AnySpecialty));
        w.Policy();
        var ev = await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks, t => t.EventId == ev.EventId);
        Assert.Equal(new[] { janitor }, w.Offers(task).Select(o => o.StaffUserId).ToArray());
        Assert.Single(w.Store.Values.OfType<AuditLog>(), a => a.Action == "UPDATE_TASK_TYPE_SPECIALTIES");

        // Any specialty: both are now eligible for manual assignment too.
        await admin.Save(taskType.TaskTypeId, new(true, null), default);
        var assignable = await w.Operator(operatorId).AssignableStaff(task.TaskId, default);
        Assert.Equal(new[] { cashier, janitor }.Order(), assignable.Select(a => a.UserId).Order());
        Assert.Empty(w.Store.Values.OfType<SystemSetting>());
        Assert.Null(taskType.RequiredSpecialtyId);
        await Assert.ThrowsAsync<AppError>(() => admin.Save(taskType.TaskTypeId, new(false, [Guid.NewGuid(), janitorSpecialty.SpecialtyId]), default));

        Assert.Equal("TASK_TYPE_SPECIALTY_REQUIRED", (await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            admin.Save(taskType.TaskTypeId, new(false, []), default))).Code);
        Assert.Equal("STAFF_SPECIALTY_NOT_FOUND", (await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            admin.Save(taskType.TaskTypeId, new(false, [Guid.NewGuid()]), default))).Code);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            new TaskTypeSpecialtyRules(w.Store, new MonitoringSetupTests.User("MANAGER"), w.Clock).List(default))).Code);
    }

    [Fact]
    public async Task NoSpecialtyEligibleAssigneeCreatesAnOperatorExceptionWithoutAnOffer()
    {
        var w = new World();
        var staff = w.Staff("An", checkedIn: true);
        w.Store.Values.OfType<UserAccount>().Single(u => u.UserId == staff).SpecialtyId = Guid.NewGuid();
        var op = w.User("OPERATOR", "Olivia");
        w.Policy();

        await w.Raise("CRITICAL");

        var task = Assert.Single(w.Tasks);
        Assert.Empty(w.Offers(task));
        Assert.Equal([op], w.Recipients(Assert.Single(w.Notifications(task, TaskNotifier.NeedsAssignment))));
    }

    [Fact]
    public async Task NoPolicyOrApprovalRequiredActionCreatesNoTask()
    {
        var w = new World(); w.Staff("An", checkedIn: true);
        await w.Raise("CRITICAL");
        Assert.Empty(w.Tasks);
        w.Policy(mode: "APPROVAL_REQUIRED");
        await w.Raise("CRITICAL");
        Assert.Empty(w.Tasks);
    }

    [Theory]
    [InlineData(false, "ACTIVE")]
    [InlineData(true, "DRAFT")]
    public async Task AutomaticPolicyDoesNotDispatchWhenItsRuleIsDisabledOrConfigurationInactive(bool ruleEnabled, string configurationStatus)
    {
        var w = new World(); w.Staff("An", checkedIn: true); w.Policy();
        Assert.Single(w.Store.Values.OfType<MonitoringRule>()).Enabled = ruleEnabled;
        Assert.Single(w.Store.Values.OfType<MonitoringConfiguration>()).Status = configurationStatus;

        await w.Raise("CRITICAL");

        Assert.Empty(w.Tasks);
    }

    [Fact]
    public async Task AmbiguousAutomaticTaskActionsDoNotDispatch()
    {
        var w = new World(); w.Staff("An", checkedIn: true); w.Policy();
        var policy = Assert.Single(w.Store.Values.OfType<SlaPolicy>());
        w.Store.Values.Add(new SlaPolicyAction { ActionId = Guid.NewGuid(), PolicyId = policy.PolicyId, ActionType = "CREATE_OPERATIONAL_TASK",
            ExecutionMode = "AUTOMATIC", ConditionJson = """{"alert_level":"CRITICAL"}""",
            TaskTypeId = w.Store.Values.OfType<TaskType>().Single().TaskTypeId, ActionParametersJson = "{}", IsEnabled = true });

        await w.Raise("CRITICAL");

        Assert.Empty(w.Tasks);
    }

    [Fact]
    public async Task PolicyAttachedToANonOperationalRuleDoesNotDispatch()
    {
        var w = new World(); w.Staff("An", checkedIn: true); w.Policy();
        var rule = Assert.Single(w.Store.Values.OfType<MonitoringRule>());
        rule.OutcomeType = "INCIDENT"; rule.EventTypeId = null;

        await w.Raise("CRITICAL");

        Assert.Empty(w.Tasks);
    }

    [Fact]
    public async Task EscalationNotifiesAtWarningThenCreatesOneCriticalTask()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var op = w.User("OPERATOR", "Olivia"); w.Policy();
        var ev = await w.Raise("WARNING");
        await w.Dispatch.Raised(ev, "WARNING", default);
        Assert.Empty(w.Tasks);
        Assert.Empty(w.Store.Values.OfType<TaskOffer>());
        var warning = Assert.Single(w.Store.Values.OfType<Notification>());
        Assert.Equal((ev.EventId, "WARNING", (Guid?)null), (warning.EventId, warning.Severity, warning.TaskId));
        Assert.Equal([op], w.Recipients(warning));

        ev.Priority = "CRITICAL";
        await w.Dispatch.Raised(ev, "WARNING", default);
        await w.Dispatch.Raised(ev, "CRITICAL", default);
        var task = Assert.Single(w.Tasks);
        Assert.Equal("MEDIUM", task.Priority);
        Assert.Equal(ev.EventId, task.EventId);
        var created = Assert.Single(w.Notifications(task, TaskNotifier.Created));
        Assert.Equal([op], w.Recipients(created));
        Assert.Equal(ev.EventId, created.EventId);
        Assert.Empty(w.Notifications(task, TaskNotifier.PriorityRaised));
        Assert.Single(w.Notifications(task, TaskNotifier.Offer));
        Assert.Single(w.Offers(task));
        Assert.Single(w.Store.Values.OfType<Notification>(), n => n.TaskId is null && n.EventId == ev.EventId);
        var offer = Assert.Single(await w.StaffTasks(a).Offers(true, default));
        Assert.Equal("MEDIUM", offer.Priority);
        var view = Assert.Single(await w.Views.Tasks([task], default));
        Assert.Equal("MEDIUM", view.Priority);
        Assert.Equal("MEDIUM", view.SlaPriorityCode);
        Assert.Equal(TaskVerificationMode.Auto, task.VerificationMode);
        Assert.Null(view.RaisedFrom);
    }

    [Fact]
    public async Task CriticalSlaPriorityForcesManualVerificationIndependentlyOfEventAlertLevel()
    {
        var w = new World(); w.Staff("An", checkedIn: true); w.Policy(priorityCode: "CRITICAL");

        await w.Raise("CRITICAL");

        var task = Assert.Single(w.Tasks);
        Assert.Equal("CRITICAL", task.Priority);
        Assert.Equal((TaskVerificationMode.Manual, TaskVerificationMethod.OperatorEvidence),
            (task.VerificationMode, task.VerificationMethod));
        var snapshot = IncidentSlaPolicyService.ReadSnapshot(task.SlaSnapshotJson);
        Assert.Equal("CRITICAL", snapshot?.PriorityCode);
    }

    [Fact]
    public async Task FirstValidAcceptanceWinsAndOtherOffersAreWithdrawn()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true); w.Policy();
        await w.Raise("CRITICAL");
        var offerA = w.OfferFor(a); var offerB = w.OfferFor(b);

        var result = await w.StaffTasks(a).Respond(offerA.OfferId, new(TaskResponse.HandleNow, null, null), default);
        Assert.Equal(WorkTaskStatus.InProgress, result.Task!.Status);
        Assert.Equal(a, result.Task.AssigneeUserId); Assert.Equal(Now, result.Task.StartedAt);
        Assert.Equal(TaskOfferStatus.Cancelled, offerB.Status); Assert.Equal("TAKEN_BY_OTHER", offerB.DeclineReasonCode);

        var taken = await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(b).Respond(offerB.OfferId, new(TaskResponse.HandleNow, null, null), default));
        Assert.Equal("TASK_ALREADY_TAKEN", taken.Code); Assert.Contains("An", taken.Message);
        var closed = Assert.Single(await w.StaffTasks(b).Offers(false, default));
        Assert.Equal((TaskOfferStatus.Cancelled, "TAKEN_BY_OTHER"), (closed.Status, closed.ClosedReason));
    }

    [Fact]
    public async Task HandleLaterKeepsResponsibilityWithAPlannedStartInsideTheShift()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); w.Policy();
        await w.Raise("CRITICAL");
        var offer = w.OfferFor(a); var staff = w.StaffTasks(a);

        foreach (var invalid in new DateTime?[] { null, Now.AddMinutes(-1), Now.AddHours(7) })
            Assert.Equal("INVALID_PLANNED_START", (await Assert.ThrowsAsync<DomainException>(() => staff.Respond(offer.OfferId, new(TaskResponse.HandleLater, invalid, null), default))).Code);

        var accepted = (await staff.Respond(offer.OfferId, new(TaskResponse.HandleLater, Now.AddMinutes(15), null), default)).Task!;
        Assert.Equal((WorkTaskStatus.Accepted, Now.AddMinutes(15), (DateTime?)null), (accepted.Status, accepted.PlannedStartAt, accepted.StartedAt));
        Assert.Single(await staff.Tasks(null, default));

        w.Clock.UtcNow = Now.AddMinutes(10);
        var started = await staff.Start(accepted.TaskId, default);
        Assert.Equal((WorkTaskStatus.InProgress, Now.AddMinutes(10)), (started.Status, started.StartedAt));
        Assert.Equal(WorkTaskStatus.InProgress, (await staff.Start(accepted.TaskId, default)).Status);
    }

    [Fact]
    public async Task CannotHandleNeedsAReasonAndAllDeclinedGoesToTheOperator()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true); var op = w.User("OPERATOR", "Olivia"); w.Policy();
        await w.Raise("CRITICAL");
        Assert.Equal("REASON_REQUIRED", (await Assert.ThrowsAsync<DomainException>(() => w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.CannotHandle, null, " "), default))).Code);

        Assert.Equal("INVALID_DECLINE_REASON", (await Assert.ThrowsAsync<DomainException>(() => w.StaffTasks(a).Respond(
            w.OfferFor(a).OfferId, new(TaskResponse.CannotHandle, null, "Helping a customer"), default))).Code);

        Assert.Null((await w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.CannotHandle, null, $" {TaskDeclineReason.Busy} "), default)).Task);
        Assert.Equal(TaskDeclineReason.Busy, w.OfferFor(a).DeclineReasonCode);
        var task = Assert.Single(w.Tasks);
        Assert.Empty(w.Notifications(task, TaskNotifier.NeedsAssignment));
        await w.StaffTasks(b).Respond(w.OfferFor(b).OfferId, new(TaskResponse.CannotHandle, null, TaskDeclineReason.Unavailable), default);
        Assert.Equal([op], w.Recipients(Assert.Single(w.Notifications(task, TaskNotifier.NeedsAssignment))));
        Assert.Equal(WorkTaskStatus.Offered, task.Status);
        Assert.True(Assert.Single(await w.Operator(op).List(null, true, default)).NeedsAssignment);
    }

    [Fact]
    public async Task AcceptingRequiresACurrentCheckInAndRespectsTheWorkloadLimit()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); w.Policy();
        await w.Raise("CRITICAL");
        w.ActiveTasks(a, 1);
        Assert.Equal(1, (await w.StaffTasks(a).Eligibility(default)).ActiveTasks);
        foreach (var active in w.Store.Values.OfType<WorkTask>().Where(t => t.CurrentAssigneeUserId == a).ToList()) w.Store.Values.Remove(active);
        w.ActiveTasks(a, 2);
        Assert.Equal("WORKLOAD_LIMIT", (await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.HandleNow, null, null), default))).Code);
        foreach (var task in w.Store.Values.OfType<WorkTask>().Where(t => t.CurrentAssigneeUserId == a).ToList())
            w.Store.Values.Remove(task);
        w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == a).CheckOutAt = Now;
        Assert.Equal("NOT_ON_SHIFT", (await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.HandleNow, null, null), default))).Code);
    }

    [Fact]
    public async Task DispatchExpandsThroughFiveTopologyRingsWithoutRepeatingStaffOrResettingSla()
    {
        var w = new World(); var same = w.Staff("Same", checkedIn: true); var op = w.User("OPERATOR", "Olivia"); w.Policy();
        var remaining = new Zone { ZoneId = Guid.NewGuid(), FloorId = w.Floor.FloorId, Code = "D", Name = "Zone D" };
        var adjacentFloor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = w.Market.SupermarketId, FloorNumber = 1, Name = "Floor 1" };
        var otherFloor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = w.Market.SupermarketId, FloorNumber = 5, Name = "Floor 5" };
        var adjacentFloorZone = new Zone { ZoneId = Guid.NewGuid(), FloorId = adjacentFloor.FloorId, Code = "A1", Name = "Floor 1 zone" };
        var otherFloorZone = new Zone { ZoneId = Guid.NewGuid(), FloorId = otherFloor.FloorId, Code = "A5", Name = "Floor 5 zone" };
        w.Store.Values.AddRange([remaining, adjacentFloor, otherFloor, adjacentFloorZone, otherFloorZone,
            new ZoneAdjacency { ZoneAdjacencyId = Guid.NewGuid(), ZoneId = w.Zone.ZoneId, AdjacentZoneId = w.OtherZone.ZoneId, CreatedAt = Now }]);
        var adjacent = w.Staff("Adjacent", checkedIn: true, w.OtherZone);
        var sameFloor = w.Staff("Same floor", checkedIn: true, remaining);
        var nearFloor = w.Staff("Near floor", checkedIn: true, adjacentFloorZone);
        var farFloor = w.Staff("Far floor", checkedIn: true, otherFloorZone);
        await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        var deadlines = (task.ResponseDeadlineAt, task.ResolutionDeadlineAt, task.SlaSnapshotJson);
        Assert.Equal((same, 1, TaskDispatchScope.SameZone), (Assert.Single(w.Offers(task)).StaffUserId, Assert.Single(w.Offers(task)).WaveNumber, Assert.Single(w.Offers(task)).DispatchScope));
        Assert.Equal(0, await w.Dispatch.Tick(default));

        w.Clock.UtcNow = Now.AddSeconds(60);
        Assert.Equal(1, await w.Dispatch.Tick(default));
        w.Clock.UtcNow = Now.AddSeconds(120); Assert.Equal(1, await w.Dispatch.Tick(default));
        w.Clock.UtcNow = Now.AddSeconds(180); Assert.Equal(1, await w.Dispatch.Tick(default));
        w.Clock.UtcNow = Now.AddSeconds(240); Assert.Equal(1, await w.Dispatch.Tick(default));
        Assert.Equal(
            new[]
            {
                (same, 1, TaskDispatchScope.SameZone),
                (adjacent, 2, TaskDispatchScope.AdjacentSameFloor),
                (sameFloor, 3, TaskDispatchScope.RemainingSameFloor),
                (nearFloor, 4, TaskDispatchScope.AdjacentFloor),
                (farFloor, 5, TaskDispatchScope.OtherFloor)
            },
            w.Offers(task).OrderBy(o => o.WaveNumber).Select(o => (o.StaffUserId, o.WaveNumber, o.DispatchScope)).ToArray());
        Assert.Equal(5, w.Notifications(task, TaskNotifier.Offer).Count);
        Assert.Equal(5, w.Notifications(task, TaskNotifier.DispatchRing).Count);
        Assert.Equal(5, w.Offers(task).Select(o => o.StaffUserId).Distinct().Count());
        Assert.Equal(deadlines, (task.ResponseDeadlineAt, task.ResolutionDeadlineAt, task.SlaSnapshotJson));
        Assert.Single(w.Tasks);
        Assert.Equal((5, 5, (DateTime?)null), ((await w.StaffTasks(farFloor).Offers(true, default)).Single().Attempt,
            (await w.StaffTasks(farFloor).Offers(true, default)).Single().MaxAttempts,
            (await w.StaffTasks(farFloor).Offers(true, default)).Single().NextAlertAt));

        w.Clock.UtcNow = Now.AddSeconds(300); Assert.Equal(1, await w.Dispatch.Tick(default));
        Assert.All(w.Offers(task), o => Assert.Equal((TaskOfferStatus.Expired, "NO_RESPONSE"), (o.Status, o.DeclineReasonCode)));
        Assert.Equal([op], w.Recipients(Assert.Single(w.Notifications(task, TaskNotifier.NeedsAssignment))));
        w.Clock.UtcNow = Now.AddSeconds(360); Assert.Equal(0, await w.Dispatch.Tick(default));
        Assert.Single(w.Notifications(task, TaskNotifier.NeedsAssignment));
        Assert.Equal(5, w.Notifications(task, TaskNotifier.Offer).Count);
    }

    [Fact]
    public async Task DispatchUsesPolicyTimeoutAndIgnoresLegacyMaxRetryCount()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); w.Policy(offerTimeoutSec: 30);
        w.Store.Values.Add(new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = TaskRules.RetryIntervalSetting, SettingValue = "10", ValueType = "INTEGER", UpdatedAt = Now });
        w.Store.Values.Add(new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = TaskRules.MaxRetryCountSetting, SettingValue = "1", ValueType = "INTEGER", UpdatedAt = Now });
        await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        var first = Assert.Single(await w.StaffTasks(a).Offers(true, default));
        Assert.Equal((5, Now.AddSeconds(30)), (first.MaxAttempts, first.NextAlertAt));
        w.Clock.UtcNow = Now.AddSeconds(10); Assert.Equal(0, await w.Dispatch.Tick(default));
        w.Clock.UtcNow = Now.AddSeconds(30); Assert.Equal(1, await w.Dispatch.Tick(default));
        w.Clock.UtcNow = Now.AddSeconds(60); Assert.Equal(0, await w.Dispatch.Tick(default));
        Assert.Single(w.Notifications(task, TaskNotifier.Offer));
        Assert.Equal(5, w.Notifications(task, TaskNotifier.DispatchRing).Count);
        Assert.All(w.Offers(task), o => Assert.Equal(TaskOfferStatus.Expired, o.Status));
    }

    [Fact]
    public async Task RetryUsesSystemSettingsForLegacyTasksWithoutSlaMetadata()
    {
        var w = new World(); w.Staff("An", checkedIn: true); w.Policy();
        w.Store.Values.Add(new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = TaskRules.RetryIntervalSetting, SettingValue = "30", ValueType = "INTEGER", UpdatedAt = Now });
        w.Store.Values.Add(new SystemSetting { SettingId = Guid.NewGuid(), SettingKey = TaskRules.MaxRetryCountSetting, SettingValue = "1", ValueType = "INTEGER", UpdatedAt = Now });
        await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        Assert.Equal(60, await w.Dispatch.OfferTimeout(task, default));

        // Tasks persisted before SLA cutover have neither a policy link nor a timing snapshot.
        task.SlaSnapshotJson = null;
        task.SlaPolicyId = null;

        Assert.Equal(30, await w.Dispatch.OfferTimeout(task, default));
        Assert.Equal((30, 5), await w.Dispatch.Retry(default));
    }

    [Fact]
    public async Task ClearedEventWithdrawsOpenOffersButKeepsAcceptedTasks()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true); w.Policy();
        var open = await w.Raise("CRITICAL");
        var accepted = await w.Raise("CRITICAL", w.OtherCamera);
        var acceptedTask = w.Tasks.Single(t => t.EventId == accepted.EventId);
        await w.StaffTasks(a).Respond(w.Offers(acceptedTask).Single(o => o.StaffUserId == a).OfferId, new(TaskResponse.HandleLater, Now.AddMinutes(10), null), default);

        foreach (var ev in new[] { open, accepted }) { ev.ClearedAt = Now; ev.Status = "CLEARED"; await w.Dispatch.Cleared(ev, default); }

        var openTask = w.Tasks.Single(t => t.EventId == open.EventId);
        Assert.Equal(WorkTaskStatus.Cancelled, openTask.Status);
        Assert.All(w.Offers(openTask), o => Assert.Equal((TaskOfferStatus.Cancelled, "EVENT_CLEARED"), (o.Status, o.DeclineReasonCode)));
        Assert.Equal(new[] { a, b }.Order(), w.Recipients(Assert.Single(w.Notifications(openTask, TaskNotifier.OfferWithdrawn))).Order());
        Assert.Equal(WorkTaskStatus.Accepted, acceptedTask.Status);
        Assert.Equal([a], w.Recipients(Assert.Single(w.Notifications(acceptedTask, TaskNotifier.EventCleared))));
        var view = Assert.Single(await w.StaffTasks(a).Tasks(null, default));
        Assert.Equal(Now, view.EventClearedAt);
    }

    [Fact]
    public async Task CheckInOpensFifteenMinutesBeforeTheShiftAndClosesAtItsEnd()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: false);
        var assignment = w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == a);
        var staff = w.StaffTasks(a);
        w.Clock.UtcNow = new DateTime(2026, 10, 11, 0, 44, 0, DateTimeKind.Utc); // 07:44 local
        Assert.Equal("CHECK_IN_TOO_EARLY", (await Assert.ThrowsAsync<AppError>(() => staff.CheckIn(assignment.ShiftAssignmentId, default))).Code);
        Assert.False((await staff.Eligibility(default)).CheckedIn);
        w.Clock.UtcNow = new DateTime(2026, 10, 11, 0, 45, 0, DateTimeKind.Utc); // 07:45 local
        var shift = await staff.CheckIn(assignment.ShiftAssignmentId, default);
        Assert.Equal((w.Clock.UtcNow, new DateTime(2026, 10, 11, 1, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 11, 9, 0, 0, DateTimeKind.Utc)), (shift.CheckInAt!.Value, shift.StartsAt, shift.EndsAt));
        Assert.Equal(w.Zone.Name, Assert.Single(shift.Zones).ZoneName);
        // Checked in before the start but not yet on shift.
        Assert.False((await staff.Eligibility(default)).CheckedIn);
        w.Clock.UtcNow = Now;
        var eligibility = await staff.Eligibility(default);
        Assert.True(eligibility.CheckedIn); Assert.Equal((0, 2), (eligibility.ActiveTasks, eligibility.MaxActiveTasks));

        var other = w.Staff("Binh", checkedIn: false);
        w.Clock.UtcNow = Now.AddHours(6);
        Assert.Equal("SHIFT_ENDED", (await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(other).CheckIn(w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == other).ShiftAssignmentId, default))).Code);
        Assert.Equal("NOT_FOUND", (await Assert.ThrowsAsync<AppError>(() => staff.CheckIn(w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == other).ShiftAssignmentId, default))).Code);
    }

    [Fact]
    public async Task RepeatedCheckInKeepsTheFirstTimestamp()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: false);
        w.Store.Values.OfType<Shift>().Single().EndTime = new(12, 0);
        var assignment = w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == a);
        w.Clock.UtcNow = Now;
        var first = await w.StaffTasks(a).CheckIn(assignment.ShiftAssignmentId, default);
        w.Clock.UtcNow = Now.AddMinutes(10);
        var retry = await w.StaffTasks(a).CheckIn(assignment.ShiftAssignmentId, default);
        Assert.Equal(Now, first.CheckInAt);
        Assert.Equal(Now, retry.CheckInAt);
        Assert.Equal(Now, assignment.CheckInAt);
        Assert.Null(assignment.CheckOutAt);
    }

    [Fact]
    public async Task CheckInAtTheExactShiftEndIsRejectedWithoutSavingAttendance()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: false);
        w.Store.Values.OfType<Shift>().Single().EndTime = new(12, 0);
        var assignment = w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == a);
        w.Clock.UtcNow = new DateTime(2026, 10, 11, 5, 0, 0, DateTimeKind.Utc); // 12:00 local, four-hour shift
        var error = await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(a).CheckIn(assignment.ShiftAssignmentId, default));
        Assert.Equal("SHIFT_ENDED", error.Code);
        Assert.Null(assignment.CheckInAt);
        Assert.Null(assignment.CheckOutAt);
    }

    [Theory]
    [InlineData(44, false)]
    [InlineData(45, true)]
    public async Task FourHourShiftCheckInOpensExactlyFifteenMinutesBeforeStart(int minute, bool allowed)
    {
        var w = new World(); var a = w.Staff("An", checkedIn: false);
        w.Store.Values.OfType<Shift>().Single().EndTime = new(12, 0);
        var assignment = w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == a);
        w.Clock.UtcNow = new DateTime(2026, 10, 11, 0, minute, 0, DateTimeKind.Utc); // 07:44 / 07:45 local
        if (allowed)
            Assert.Equal(w.Clock.UtcNow, (await w.StaffTasks(a).CheckIn(assignment.ShiftAssignmentId, default)).CheckInAt);
        else
        {
            Assert.Equal("CHECK_IN_TOO_EARLY", (await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(a).CheckIn(assignment.ShiftAssignmentId, default))).Code);
            Assert.Null(assignment.CheckInAt);
        }
        Assert.False((await w.StaffTasks(a).Eligibility(default)).CheckedIn);
    }

    [Fact]
    public async Task CheckOutOpensAtTheShiftEndAndKeepsTheFirstTime()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: false); var other = w.Staff("Binh", checkedIn: false);
        var assignment = w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == a);
        var staff = w.StaffTasks(a);
        w.Clock.UtcNow = Now;
        Assert.Equal("NOT_CHECKED_IN", (await Assert.ThrowsAsync<AppError>(() => staff.CheckOut(assignment.ShiftAssignmentId, default))).Code);
        await staff.CheckIn(assignment.ShiftAssignmentId, default);
        w.Clock.UtcNow = new DateTime(2026, 10, 11, 8, 59, 0, DateTimeKind.Utc); // 15:59 local, shift ends 16:00
        Assert.Equal("CHECK_OUT_TOO_EARLY", (await Assert.ThrowsAsync<AppError>(() => staff.CheckOut(assignment.ShiftAssignmentId, default))).Code);
        Assert.Null(assignment.CheckOutAt);

        var endsAt = new DateTime(2026, 10, 11, 9, 0, 0, DateTimeKind.Utc);
        w.Clock.UtcNow = endsAt;
        var shift = await staff.CheckOut(assignment.ShiftAssignmentId, default);
        Assert.Equal((endsAt, endsAt), (shift.CheckOutAt!.Value, assignment.CheckOutAt!.Value));
        w.Clock.UtcNow = endsAt.AddMinutes(30);
        Assert.Equal(endsAt, (await staff.CheckOut(assignment.ShiftAssignmentId, default)).CheckOutAt);
        Assert.Equal("NOT_FOUND", (await Assert.ThrowsAsync<AppError>(() => staff.CheckOut(w.Store.Values.OfType<ShiftAssignment>().Single(s => s.UserId == other).ShiftAssignmentId, default))).Code);
    }

    [Fact]
    public void OvernightShiftEndsTheNextDay()
    {
        var calendar = new StoreCalendar(StoreCalendar.Zone(null));
        var (start, end) = calendar.Window(new DateOnly(2026, 10, 11), new TimeOnly(22, 0), new TimeOnly(6, 0));
        Assert.Equal(new DateTime(2026, 10, 11, 15, 0, 0, DateTimeKind.Utc), start);
        Assert.Equal(new DateTime(2026, 10, 11, 23, 0, 0, DateTimeKind.Utc), end);
    }

    [Fact]
    public async Task OperatorManualAssignmentWaitsForStaffAcceptanceAndStaffOnlySeeOwnData()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true, zone: w.OtherZone); var op = w.User("OPERATOR", "Olivia"); w.Policy();
        await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);

        var candidates = await w.Operator(op).AssignableStaff(task.TaskId, default);
        Assert.Equal([a, b], candidates.Select(c => c.UserId).ToArray()); Assert.True(candidates[0].AssignedToZone); Assert.False(candidates[1].AssignedToZone);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => w.Operator(a).Assign(task.TaskId, new(b, null), default))).Code);

        var boardVersion = task.UpdatedAt;
        var proposed = await w.Operator(op).Assign(task.TaskId, new(b, "Nearest free staff", boardVersion), default);
        Assert.Equal((WorkTaskStatus.Offered, (Guid?)null, (DateTime?)null), (proposed.Status, proposed.AssigneeUserId, proposed.AcceptedAt));
        Assert.NotEqual(boardVersion, proposed.UpdatedAt);
        Assert.Equal("TASK_CHANGED", (await Assert.ThrowsAsync<AppError>(() => w.Operator(op).Assign(task.TaskId, new(a, null, boardVersion), default))).Code);
        Assert.Equal((TaskOfferStatus.Cancelled, "MANUALLY_ASSIGNED"), (w.OfferFor(a).Status, w.OfferFor(a).DeclineReasonCode));
        var manualOffer = w.OfferFor(b);
        Assert.Equal((TaskOfferStatus.Pending, TaskDispatchScope.Manual), (manualOffer.Status, manualOffer.DispatchScope));
        var manualView = await w.StaffTasks(b).Offer(manualOffer.OfferId, default);
        Assert.Equal((1, 1, (DateTime?)null, 1), (manualView.Attempt, manualView.MaxAttempts, manualView.NextAlertAt, manualView.Recipients));
        Assert.Contains(w.Notifications(task, TaskNotifier.Offer), n => w.Recipients(n).SequenceEqual([b]));
        Assert.Single(await w.Inbox(b).List(default), n => n.Type == TaskNotifier.Offer);

        var assigned = (await w.StaffTasks(b).Respond(manualOffer.OfferId,
            new(TaskResponse.HandleLater, Now.AddMinutes(15), null), default)).Task!;
        Assert.Equal((WorkTaskStatus.Accepted, b, TaskAssignmentType.Manual, Now.AddMinutes(15)),
            (assigned.Status, assigned.AssigneeUserId, assigned.AssignmentType, assigned.PlannedStartAt));
        Assert.Equal(1, await w.Inbox(b).ReadAll(default));
        Assert.All(await w.Inbox(b).List(default), n => Assert.NotNull(n.ReadAt));

        // An offered Staff member may still read the task; an uninvolved one may not.
        Assert.Equal(task.TaskId, (await w.Operator(a).Get(task.TaskId, default)).TaskId);
        var stranger = w.Staff("Chi", checkedIn: true);
        Assert.Equal("NOT_FOUND", (await Assert.ThrowsAsync<AppError>(() => w.Operator(stranger).Get(task.TaskId, default))).Code);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(op).Tasks(null, default))).Code);
    }

    [Fact]
    public async Task DecliningAManualAssignmentReturnsTheUnassignedTaskToTheOperator()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var op = w.User("OPERATOR", "Olivia"); w.Policy();
        await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);

        await w.Operator(op).Assign(task.TaskId, new(a, null, task.UpdatedAt), default);
        var offer = w.Offers(task).Single(o => o.DispatchScope == TaskDispatchScope.Manual);
        Assert.Null((await w.StaffTasks(a).Respond(offer.OfferId,
            new(TaskResponse.CannotHandle, null, TaskDeclineReason.Other), default)).Task);

        Assert.Equal((WorkTaskStatus.Offered, (Guid?)null), (task.Status, task.CurrentAssigneeUserId));
        Assert.Equal((TaskOfferStatus.Declined, TaskDeclineReason.Other), (offer.Status, offer.DeclineReasonCode));
        var proposal = Assert.Single(w.Store.Values.OfType<TaskAssignmentHistory>(), h => h.AssignmentType == TaskAssignmentType.Manual);
        Assert.Equal((OfferStatus.Declined, op, TaskAssignmentType.Manual), (proposal.Status, proposal.AssignedByUserId, proposal.AssignmentType));
        Assert.Single(w.Notifications(task, TaskNotifier.NeedsAssignment));
    }

    [Fact]
    public async Task ExpiredManualAssignmentDoesNotRestartAutomaticDispatch()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var op = w.User("OPERATOR", "Olivia"); w.Policy();
        await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        await w.Operator(op).Assign(task.TaskId, new(a, null, task.UpdatedAt), default);
        var manual = w.Offers(task).Single(o => o.DispatchScope == TaskDispatchScope.Manual);

        w.Clock.UtcNow = manual.ExpiresAt;
        Assert.Equal(1, await w.Dispatch.Tick(default));

        Assert.Equal((TaskOfferStatus.Expired, "NO_RESPONSE"), (manual.Status, manual.DeclineReasonCode));
        Assert.DoesNotContain(w.Offers(task), o => o.Status == TaskOfferStatus.Pending);
        Assert.Equal(OfferStatus.Expired, w.Store.Values.OfType<TaskAssignmentHistory>().Single(h => h.AssignmentType == TaskAssignmentType.Manual).Status);
        Assert.Single(w.Notifications(task, TaskNotifier.NeedsAssignment));
    }

    [Fact]
    public async Task StartingTheCurrentAssignmentCancelsAPendingManualReassignment()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true);
        var op = w.User("OPERATOR", "Olivia"); w.Policy(); await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        await w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.HandleLater, Now.AddMinutes(10), null), default);

        await w.Operator(op).Assign(task.TaskId, new(b, "Rebalance workload", task.UpdatedAt), default);
        var proposal = w.Offers(task).Single(o => o.StaffUserId == b && o.DispatchScope == TaskDispatchScope.Manual);
        await w.StaffTasks(a).Start(task.TaskId, default);

        Assert.Equal((TaskOfferStatus.Cancelled, "TASK_STARTED"), (proposal.Status, proposal.DeclineReasonCode));
        Assert.Equal("TASK_ALREADY_TAKEN", (await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(b).Respond(
            proposal.OfferId, new(TaskResponse.HandleNow, null, null), default))).Code);
        Assert.Equal(a, task.CurrentAssigneeUserId);
    }

    [Fact]
    public async Task OperatorAssignmentRejectsAStaleTaskWithoutChangingItsAssigneeOrOffers()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var op = w.User("OPERATOR", "Olivia"); w.Policy();
        await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        var staleVersion = task.UpdatedAt;
        // A Staff acceptance occurs after the Operator loaded the board.
        await w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.HandleLater, Now.AddMinutes(10), null), default);
        Assert.Equal("TASK_CHANGED", (await Assert.ThrowsAsync<AppError>(() => w.Operator(op).Assign(task.TaskId, new(a, null, staleVersion), default))).Code);
        Assert.Equal(a, task.CurrentAssigneeUserId);
        Assert.Equal(TaskAssignmentType.Offer, (await w.Operator(op).Get(task.TaskId, default)).AssignmentType);
        Assert.Empty(w.Notifications(task, TaskNotifier.Assigned));
    }

    [Fact]
    public async Task OutsideZoneAssignmentAndReassignmentRequireAnAuditReason()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true, zone: w.OtherZone);
        var op = w.User("OPERATOR", "Olivia"); w.Policy(); await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        Assert.Equal("REASON_REQUIRED", (await Assert.ThrowsAsync<DomainException>(() => w.Operator(op).Assign(task.TaskId, new(b, " ", task.UpdatedAt), default))).Code);
        Assert.Null(task.CurrentAssigneeUserId);
        await w.Operator(op).Assign(task.TaskId, new(a, null, task.UpdatedAt), default);
        var offerA = w.Offers(task).Single(o => o.StaffUserId == a && o.DispatchScope == TaskDispatchScope.Manual);
        await w.StaffTasks(a).Respond(offerA.OfferId, new(TaskResponse.HandleLater, Now.AddMinutes(10), null), default);
        Assert.Equal(a, task.CurrentAssigneeUserId);
        Assert.Equal("REASON_REQUIRED", (await Assert.ThrowsAsync<DomainException>(() => w.Operator(op).Assign(task.TaskId, new(b, null, task.UpdatedAt), default))).Code);
        Assert.Equal(a, task.CurrentAssigneeUserId);
        var proposed = await w.Operator(op).Assign(task.TaskId, new(b, "Cross-zone support", task.UpdatedAt), default);
        Assert.Equal(a, proposed.AssigneeUserId);
        var offerB = w.Offers(task).Single(o => o.StaffUserId == b && o.DispatchScope == TaskDispatchScope.Manual);
        var assigned = (await w.StaffTasks(b).Respond(offerB.OfferId, new(TaskResponse.HandleNow, null, null), default)).Task!;
        Assert.Equal(b, assigned.AssigneeUserId);
        Assert.Equal("Cross-zone support", w.Store.Values.OfType<TaskAssignmentHistory>().Single(h => h.AssignmentType == TaskAssignmentType.Manual && h.StaffUserId == b).Reason);
    }

    [Fact]
    public async Task NeedsAssignmentFilterIsAppliedBeforeTheTwoHundredTaskLimit()
    {
        var w = new World(); var assignee = w.Staff("An", checkedIn: true); var op = w.User("OPERATOR", "Olivia");
        var oldestUnassigned = new WorkTask { TaskId = Guid.NewGuid(), ZoneId = w.Zone.ZoneId, Title = "Old task needing assignment",
            Status = WorkTaskStatus.Offered, CreatedAt = Now.AddDays(-1) };
        w.Store.Values.Add(oldestUnassigned);
        for (var i = 0; i < 200; i++)
            w.Store.Values.Add(new WorkTask { TaskId = Guid.NewGuid(), ZoneId = w.Zone.ZoneId, Title = $"Assigned {i}", Status = WorkTaskStatus.Offered,
                CurrentAssigneeUserId = assignee, CreatedAt = Now.AddMinutes(i) });

        var result = await w.Operator(op).List(null, true, default);

        Assert.Equal(oldestUnassigned.TaskId, Assert.Single(result).TaskId);
        Assert.True(result[0].NeedsAssignment);
    }

    [Fact]
    public async Task OperatorCannotReassignWorkAlreadyInProgressEvenWithTheCurrentVersion()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var b = w.Staff("Binh", checkedIn: true);
        var op = w.User("OPERATOR", "Olivia"); w.Policy(); await w.Raise("CRITICAL");
        var task = Assert.Single(w.Tasks);
        await w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.HandleNow, null, null), default);
        Assert.Equal("TASK_NOT_ASSIGNABLE", (await Assert.ThrowsAsync<AppError>(() => w.Operator(op).Assign(task.TaskId, new(b, "Change Staff", task.UpdatedAt), default))).Code);
        Assert.Equal(a, task.CurrentAssigneeUserId);
        Assert.Equal(WorkTaskStatus.InProgress, task.Status);
    }

    [Fact]
    public async Task MissingTaskSchemaDisablesDispatchButNotMonitoring()
    {
        var w = new World(schemaReady: false); w.Staff("An", checkedIn: true); w.Policy();
        await w.Raise("CRITICAL");
        Assert.Empty(w.Tasks);
        Assert.Equal(0, await w.Dispatch.Tick(default));
        Assert.Equal("TASK_SCHEMA_NOT_READY", (await Assert.ThrowsAsync<AppError>(() => w.StaffTasks(w.Store.Values.OfType<UserAccount>().First().UserId).Offers(true, default))).Code);
    }

    [Fact]
    public async Task EpisodeWriterNotifiesAtWarningThenCreatesOneCriticalTask()
    {
        var w = new World(); var a = w.Staff("An", checkedIn: true); var op = w.User("OPERATOR", "Olivia");
        var eventTypeId = Guid.NewGuid(); var configId = Guid.NewGuid();
        var rule = new MonitoringRuleSnapshot(Guid.NewGuid(), Guid.NewGuid(), "LONG_QUEUE", "Queue", "QUEUE_LENGTH", "PEOPLE", 1, 2, 1, 10, eventTypeId, "LONG_QUEUE", 1);
        w.Store.Values.Add(new MonitoringConfiguration { ConfigId = configId, ZoneId = w.Zone.ZoneId, Name = "Episode monitoring", Status = "ACTIVE" });
        w.Store.Values.Add(new MonitoringRule { RuleId = rule.RuleId, ConfigId = configId, EventTypeId = eventTypeId, OutcomeType = "OPERATIONAL_EVENT", Enabled = true });
        w.Store.Values.Add(new OperationalEventTypeTaskType { EventTypeId = eventTypeId, TaskTypeId = w.Store.Values.OfType<TaskType>().Single().TaskTypeId });
        w.Store.Values.Add(new OperationalEventType { EventTypeId = eventTypeId, Code = "LONG_QUEUE", Name = "Long queue", MeasurementType = "QUEUE_LENGTH" });
        w.Policy(rule.RuleId);
        var writer = new MonitoringIncidentWriter(w.Store, new Snapshots(), w.Clock, new MonitoringIncidentWriterTests.EventHistory(w.Store), w.Dispatch);
        var zone = new MonitoringZoneSnapshot(w.Zone.ZoneId, w.Zone.Name, configId, Now, [], .5m, [rule]);
        var snapshot = new MonitoringCameraSnapshot(w.Camera.CameraId, new(), "f", [zone]);
        var session = Guid.NewGuid();
        IncidentObservationCommand Command(long seq, int queue, string? severity, bool clear = false)
        {
            var measurement = new AiZoneMeasurement(zone.ZoneId, zone.ConfigId, zone.ConfigVersion, queue, queue);
            return new(snapshot, zone, rule, new(1, session, session, seq, Now.AddSeconds(seq), seq * 1000, "f", [measurement]), measurement,
                new(new(), severity, 1000, 0, clear ? "RECOVERY_SUSTAINED" : "THRESHOLD_SUSTAINED", true, clear), true);
        }
        await writer.Apply(Command(1, 1, "WARNING"), default);
        await writer.Apply(Command(2, 1, "WARNING"), default);
        Assert.Empty(w.Tasks);
        Assert.Empty(w.Store.Values.OfType<TaskOffer>());
        var warning = Assert.Single(w.Store.Values.OfType<Notification>());
        Assert.Equal("WARNING", warning.Severity);
        Assert.Equal(Assert.Single(w.Store.Values.OfType<OperationalEvent>()).EventId, warning.EventId);
        Assert.Null(warning.TaskId);
        Assert.Equal([op], w.Recipients(warning));
        await writer.Apply(Command(3, 3, "CRITICAL"), default);
        await writer.Apply(Command(4, 3, "CRITICAL"), default);
        var task = Assert.Single(w.Tasks);
        Assert.Equal("MEDIUM", task.Priority);
        Assert.Equal(warning.EventId, task.EventId);
        Assert.Empty(w.Notifications(task, TaskNotifier.PriorityRaised));
        Assert.Single(w.Notifications(task, TaskNotifier.Offer));
        Assert.Single(w.Offers(task));
        await w.StaffTasks(a).Respond(w.OfferFor(a).OfferId, new(TaskResponse.HandleNow, null, null), default);
        await writer.Apply(Command(5, 0, null, true), default);
        Assert.Equal(WorkTaskStatus.InProgress, task.Status);
        Assert.Single(w.Notifications(task, TaskNotifier.EventCleared));
    }

    private sealed class World
    {
        public MonitoringSetupTests.MemoryStore Store { get; } = new();
        public Clock Clock { get; } = new() { UtcNow = Now };
        public StoreCalendar Calendar { get; } = new(StoreCalendar.Zone(null));
        public Supermarket.Domain.Supermarket Market { get; }
        public Floor Floor { get; }
        public Zone Zone { get; }
        public Zone OtherZone { get; }
        public Camera Camera { get; }
        public Camera OtherCamera { get; }
        public TaskDispatch Dispatch { get; }
        public TaskViews Views { get; }
        public OperatorQueries TaskQueries { get; }
        private readonly Schema schema;
        private readonly StaffRoster roster;
        private readonly TaskNotifier notifier;
        private readonly Guid ruleId = Guid.NewGuid(), eventTypeId = Guid.NewGuid(), shiftId = Guid.NewGuid();

        public World(bool schemaReady = true)
        {
            schema = new Schema { IsReady = schemaReady };
            Market = new Supermarket.Domain.Supermarket { SupermarketId = Guid.NewGuid(), Code = "SM-01", Name = "Test market" };
            Floor = new Floor { FloorId = Guid.NewGuid(), SupermarketId = Market.SupermarketId, FloorNumber = 2, Name = "Floor 2" };
            Zone = new Zone { ZoneId = Guid.NewGuid(), FloorId = Floor.FloorId, Code = "B", Name = "Zone B · Checkout" };
            OtherZone = new Zone { ZoneId = Guid.NewGuid(), FloorId = Floor.FloorId, Code = "C", Name = "Zone C · Produce" };
            Camera = new Camera { CameraId = Guid.NewGuid(), FloorId = Floor.FloorId, Code = "CAM-03", Name = "Checkout 3" };
            OtherCamera = new Camera { CameraId = Guid.NewGuid(), FloorId = Floor.FloorId, Code = "CAM-04", Name = "Checkout 4" };
            foreach (var role in new[] { "ADMIN", "OPERATOR", "MANAGER", "STAFF" }) Store.Values.Add(new Role { RoleId = Guid.NewGuid(), Name = role });
            var configuration = new MonitoringConfiguration { ConfigId = Guid.NewGuid(), ZoneId = Zone.ZoneId, Name = "Queue monitoring", Status = "ACTIVE" };
            var rule = new MonitoringRule { RuleId = ruleId, ConfigId = configuration.ConfigId, EventTypeId = eventTypeId, OutcomeType = "OPERATIONAL_EVENT", Enabled = true };
            var specialty = new StaffSpecialty { SpecialtyId = Guid.NewGuid(), Code = "SPC-01", Name = "Checkout Operations" };
            var taskType = new TaskType { TaskTypeId = Guid.NewGuid(), Code = "TT-01", Name = "Open Additional Checkout",
                SourceCategory = "Long queue", RequiredSpecialtyId = specialty.SpecialtyId };
            Store.Values.Add(new OperationalEventTypeTaskType { EventTypeId = eventTypeId, TaskTypeId = taskType.TaskTypeId });
            Store.Values.AddRange([Market, Floor, Zone, OtherZone, Camera, OtherCamera, configuration, rule, specialty, taskType,
                new OperationalEventType { EventTypeId = eventTypeId, Code = "LONG_QUEUE", Name = "Long queue", MeasurementType = "QUEUE_LENGTH" },
                new Shift { ShiftId = shiftId, SupermarketId = Market.SupermarketId, WeekStart = new(2026, 10, 5), Name = "Morning", StartTime = new(8, 0), EndTime = new(16, 0) }]);
            roster = new StaffRoster(Store, Calendar);
            notifier = new TaskNotifier(Store, Clock);
            Dispatch = new TaskDispatch(Store, roster, notifier, new TaskVerification(Store, Clock, notifier), Clock, schema);
            Views = new TaskViews(Store);
            TaskQueries = new OperatorQueries(Store);
        }
        public IEnumerable<WorkTask> Tasks => Store.Values.OfType<WorkTask>().Where(t => t.EventId != null);
        public Guid User(string role, string name)
        {
            var user = new UserAccount { UserId = Guid.NewGuid(), RoleId = Store.Values.OfType<Role>().Single(r => r.Name == role).RoleId, FullName = name, Email = $"{name}@test", Status = "ACTIVE",
                SpecialtyId = role == "STAFF" ? Store.Values.OfType<StaffSpecialty>().Single().SpecialtyId : null };
            Store.Values.Add(user);
            return user.UserId;
        }
        public Guid Staff(string name, bool checkedIn, Zone? zone = null)
        {
            var id = User("STAFF", name);
            var assignment = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = id, ShiftId = shiftId, WorkDate = new(2026, 10, 11), CheckInAt = checkedIn ? Now.AddHours(-2) : null };
            Store.Values.Add(assignment);
            Store.Values.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(), ShiftAssignmentId = assignment.ShiftAssignmentId, ZoneId = (zone ?? Zone).ZoneId, AssignedAt = Now.AddHours(-3) });
            return id;
        }
        public void ActiveTasks(Guid user, int count)
        {
            for (var i = 0; i < count; i++)
                Store.Values.Add(new WorkTask { TaskId = Guid.NewGuid(), ZoneId = Zone.ZoneId, Title = "Busy", Status = WorkTaskStatus.InProgress, CurrentAssigneeUserId = user });
        }
        public void Policy(Guid? rule = null, string mode = "AUTOMATIC", int offerTimeoutSec = 60, string priorityCode = "MEDIUM")
        {
            var policy = new SlaPolicy { PolicyId = Guid.NewGuid(), EventTypeId = Store.Values.OfType<MonitoringRule>().Single(r => r.RuleId == (rule ?? ruleId)).EventTypeId,
                ProblemDomain = "OPERATIONAL_EVENT", IsEnabled = true, Version = 1, PriorityCode = priorityCode,
                ResponseTargetSec = 300, ResolutionTargetSec = 3600, OfferTimeoutSec = offerTimeoutSec, WarningPercent = 80 };
            Store.Values.Add(policy);
            Store.Values.Add(new SlaPolicyAction { ActionId = Guid.NewGuid(), PolicyId = policy.PolicyId, ActionType = "NOTIFY_OPERATOR", ExecutionMode = "AUTOMATIC",
                ConditionJson = """{"alert_level":"WARNING"}""", IsEnabled = true });
            Store.Values.Add(new SlaPolicyAction { ActionId = Guid.NewGuid(), PolicyId = policy.PolicyId, ActionType = "CREATE_OPERATIONAL_TASK", ExecutionMode = mode,
                ConditionJson = """{"alert_level":"CRITICAL"}""", IsEnabled = true,
                ActionParametersJson = """{"title":"Clear the queue","instructions":"Open one more counter"}""", TaskTypeId = Store.Values.OfType<TaskType>().Single().TaskTypeId });
        }
        public async Task<OperationalEvent> Raise(string priority, Camera? camera = null)
        {
            var ev = new OperationalEvent { EventId = Guid.NewGuid(), CameraId = (camera ?? Camera).CameraId, ZoneId = Zone.ZoneId, RuleId = ruleId, EventTypeId = eventTypeId,
                Priority = priority, MetricValue = 7, DetectedAt = Clock.UtcNow, LastObservedAt = Clock.UtcNow, Status = "ACTIVE",
                MetadataJson = """{"measurementMode":"QUEUE_LENGTH","thresholdUnit":"PEOPLE"}""" };
            Store.Values.Add(ev);
            await Dispatch.Raised(ev, null, default);
            return ev;
        }
        public List<TaskOffer> Offers(WorkTask task) => Store.Values.OfType<TaskOffer>().Where(a => a.TaskId == task.TaskId).ToList();
        public TaskOffer OfferFor(Guid staff) => Store.Values.OfType<TaskOffer>().Where(a => a.StaffUserId == staff)
            .OrderByDescending(a => a.OfferedAt).ThenByDescending(a => a.OfferId).First();
        public List<Notification> Notifications(WorkTask task, string type) => Store.Values.OfType<Notification>().Where(n => n.TaskId == task.TaskId && n.NotificationType == type).ToList();
        public Guid[] Recipients(Notification notification) => Store.Values.OfType<NotificationRecipient>().Where(r => r.NotificationId == notification.NotificationId).Select(r => r.UserId).ToArray();
        public StaffTasks StaffTasks(Guid user) => new(Store, Current(user), Clock, Calendar, roster, Dispatch, Views, schema);
        public NotificationInbox Inbox(Guid user) => new(new NotificationInboxTests.StoreAdapter(Store), Current(user), Clock);
        public OperatorTasks Operator(Guid user) => new(Store, Current(user), Clock, roster, Dispatch, notifier, Views, schema,
            TaskQueries, new StandaloneTaskSlaPolicyService(Store, Clock));
        private User Current(Guid id)
        {
            var user = Store.Values.OfType<UserAccount>().Single(u => u.UserId == id);
            return new User(id, Store.Values.OfType<Role>().Single(r => r.RoleId == user.RoleId).Name);
        }
    }
    private sealed record User(Guid UserId, string Role) : ICurrentUser;
    private sealed class Snapshots : IMonitoringSnapshotReader
    {
        public Task<MonitoringCameraSnapshot[]> ReadAll(CancellationToken ct) => Task.FromResult(Array.Empty<MonitoringCameraSnapshot>());
        public Task<bool> IsCurrent(MonitoringCameraSnapshot s, Guid z, CancellationToken ct) => Task.FromResult(true);
    }
    private sealed class Queries : IMonitoringIncidentQueries
    {
        public Task EnsureSchema(CancellationToken ct) => Task.CompletedTask;
        public Task<DateTime?> LatestEndedAt(Guid zone, Guid type, CancellationToken ct) => Task.FromResult<DateTime?>(null);
        public Task<IncidentFeedView> PageForCamera(Guid camera, IncidentFeedQuery q, CancellationToken ct) => throw new NotSupportedException();
    }
    internal sealed class Clock : IClock { public DateTime UtcNow { get; set; } }
    private sealed class Schema : ITaskSchema { public bool IsReady; public Task<bool> Ready(CancellationToken ct) => Task.FromResult(IsReady); }
    internal sealed class OperatorQueries(MonitoringSetupTests.MemoryStore store) : IOperatorTaskQueries
    {
        public async Task<Guid[]> NeedingAssignmentIds(int limit, CancellationToken ct)
        {
            var openOfferTaskIds = (await store.List<TaskOffer>(a => a.Status == TaskOfferStatus.Pending, ct)).Select(a => a.TaskId).ToHashSet();
            return (await store.List<WorkTask>(t => t.Status == WorkTaskStatus.Offered && t.CurrentAssigneeUserId == null, ct))
                .Where(t => !openOfferTaskIds.Contains(t.TaskId)).OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.TaskId)
                .Take(limit).Select(t => t.TaskId).ToArray();
        }
    }
}
