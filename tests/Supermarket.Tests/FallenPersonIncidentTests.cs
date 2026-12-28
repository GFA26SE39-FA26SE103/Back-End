using Supermarket.Application;
using Supermarket.Domain;
using Xunit;

namespace Supermarket.Tests;

/// <summary>BR-19, BR-49–BR-53: the approved Fallen Person AI creates a FALLEN_PERSON Incident and dispatches TT-12 directly.</summary>
public sealed class FallenPersonIncidentTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ConfigVersion = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("LIVE")]
    [InlineData("RECORDED")]
    public async Task DetectionSavesOriginalVideoSourceForHistoricalAnalysis(string source)
    {
        var w = new World();
        w.Camera.Connection.SourceType = source;
        await w.Writer().Observe(w.Camera, w.Batch(3), w.Fall("FALLEN"), default);
        var detection = Assert.Single(w.Store.Values.OfType<IncidentDetection>());
        using var json = System.Text.Json.JsonDocument.Parse(detection.MetadataJson!);
        Assert.Equal(source, json.RootElement.GetProperty("videoSourceType").GetString());
        w.Camera.Connection.SourceType = source == "LIVE" ? "RECORDED" : "LIVE";
        Assert.Equal(source, HistoricalRecommendationReader.Origin(new(w.ZoneId, "Aisle", "FALLEN_PERSON", "Fallen person", Now,
            SourceKind: "UNKNOWN", SourceMetadata: detection.MetadataJson)));
    }

    [Fact]
    public async Task AFallEpisodeCreatesOneAiIncidentAndDispatchesFallResponseWithoutAStaffReport()
    {
        var w = new World();
        var result = await w.Writer().Observe(w.Camera, w.Batch(3), w.Fall("FALLEN"), default);

        Assert.Equal(FallIncidentOutcome.Created, result.Outcome);
        var incident = Assert.Single(w.Store.Values.OfType<Incident>());
        Assert.Equal((result.IncidentId!.Value, "AI_DETECTION", "DETECTED"), (incident.IncidentId, incident.SourceType, incident.Status));
        Assert.Null(incident.StaffReportId); Assert.Null(incident.ReportedByUserId);
        Assert.Empty(w.Store.Values.OfType<StaffReport>()); Assert.Empty(w.Store.Values.OfType<OperationalEvent>());
        Assert.Equal(w.FallenTypeId, incident.IncidentTypeId);
        Assert.NotNull(incident.SlaSnapshotJson);

        var detection = Assert.Single(w.Store.Values.OfType<IncidentDetection>());
        Assert.Equal((incident.IncidentId, w.CameraId, w.ZoneId, w.SessionId, w.EpisodeId), (detection.IncidentId, detection.CameraId, detection.ZoneId, detection.AiSessionId, detection.EpisodeId));
        Assert.Equal(("POSE", 0.8765m), (detection.DetectionMethod, detection.Confidence));
        Assert.Equal(Now.AddSeconds(-5), detection.DetectedAt); // started 5 s of source time before the batch
        Assert.Null(detection.EndedAt);

        var task = Assert.Single(w.Store.Values.OfType<WorkTask>());
        Assert.Equal((incident.IncidentId, w.FallResponseId, TaskOrigin.Incident, "CRITICAL"), (task.IncidentId, task.TaskTypeId, task.OriginType, task.Priority));
        Assert.True(task.IsMandatory);
        Assert.Equal(TaskVerificationMode.Manual, task.VerificationMode);
        Assert.NotNull(task.SlaSnapshotJson);

        var notice = Assert.Single(w.Store.Values.OfType<Notification>(), n => n.NotificationType == FallenPersonIncidents.DetectedNotice);
        Assert.Equal((task.TaskId, incident.IncidentId, (Guid?)w.CameraId), (notice.TaskId!.Value, notice.IncidentId!.Value, notice.CameraId));
        Assert.Contains(w.Store.Values.OfType<NotificationRecipient>(), r => r.NotificationId == notice.NotificationId && r.UserId == w.OperatorId);
        Assert.Single(w.Store.Values.OfType<AuditLog>(), a => a.Action == "CREATE_AI_INCIDENT" && a.EntityId == incident.IncidentId);
    }

    [Fact]
    public async Task RepeatedFramesOfTheEpisodeAreIdempotentAndItsEndNeverClosesTheIncident()
    {
        var w = new World(); var writer = w.Writer();
        var created = await writer.Observe(w.Camera, w.Batch(3), w.Fall("FALLEN"), default);
        var again = await writer.Observe(w.Camera, w.Batch(9, Now.AddSeconds(2)), w.Fall("FALLEN"), default);
        var ended = await writer.Observe(w.Camera, w.Batch(30, Now.AddSeconds(20)), w.Fall("CLEARED"), default);

        Assert.Equal((FallIncidentOutcome.Existing, created.IncidentId), (again.Outcome, again.IncidentId));
        Assert.Equal((FallIncidentOutcome.Ended, created.IncidentId), (ended.Outcome, ended.IncidentId));
        Assert.Single(w.Store.Values.OfType<Incident>()); Assert.Single(w.Store.Values.OfType<WorkTask>());
        var detection = Assert.Single(w.Store.Values.OfType<IncidentDetection>());
        Assert.Equal((Now.AddSeconds(20), (DateTime?)Now.AddSeconds(20)), (detection.LastObservedAt, detection.EndedAt));
        var incident = Assert.Single(w.Store.Values.OfType<Incident>());
        Assert.Equal(("DETECTED", (DateTime?)null), (incident.Status, incident.ClosedAt));
    }

    [Theory]
    [InlineData("CLOSED")]
    [InlineData("DISMISSED")]
    public async Task AnOpenFallIncidentInTheSameCameraAndZoneBlocksAnotherUntilItEnds(string endedStatus)
    {
        var w = new World(); var writer = w.Writer();
        var first = await writer.Observe(w.Camera, w.Batch(3), w.Fall("FALLEN"), default);
        var other = await writer.Observe(w.Camera, w.Batch(4), w.Fall("FALLEN", Guid.NewGuid()), default);
        Assert.Equal((FallIncidentOutcome.Duplicate, first.IncidentId), (other.Outcome, other.IncidentId));
        Assert.Single(w.Store.Values.OfType<Incident>());

        w.Store.Values.OfType<Incident>().Single().Status = endedStatus;
        w.Store.Values.OfType<Incident>().Single().ClosedAt = Now.AddMinutes(5);
        var later = await writer.Observe(w.Camera, w.Batch(5), w.Fall("FALLEN", Guid.NewGuid()), default);
        Assert.Equal(FallIncidentOutcome.Created, later.Outcome);
        Assert.Equal(2, w.Store.Values.OfType<Incident>().Count());
        Assert.Equal(2, w.Store.Values.OfType<WorkTask>().Count());
    }

    [Fact]
    public async Task AnyCheckedInStaffInTheZoneIsOfferedTheFallResponseWhateverTheirSpecialty()
    {
        var w = new World();
        var eligibleStaff = Enumerable.Range(0, 7).Select(_ => w.OnShiftStaff(checkedIn: true)).ToHashSet();
        Assert.Equal(7, w.Store.Values.OfType<UserAccount>().Where(u => eligibleStaff.Contains(u.UserId))
            .Select(u => u.SpecialtyId).Distinct().Count());
        var notCheckedIn = w.OnShiftStaff(checkedIn: false);
        await w.Writer().Observe(w.Camera, w.Batch(3), w.Fall("FALLEN"), default);

        var task = Assert.Single(w.Store.Values.OfType<WorkTask>());
        var offers = w.Store.Values.OfType<TaskOffer>().Where(o => o.TaskId == task.TaskId).ToArray();
        Assert.Equal(7, offers.Length);
        Assert.True(eligibleStaff.SetEquals(offers.Select(o => o.StaffUserId)));
        Assert.DoesNotContain(w.Store.Values.OfType<TaskOffer>(), o => o.StaffUserId == notCheckedIn);
        Assert.DoesNotContain(w.Store.Values.OfType<Notification>(), n => n.NotificationType == TaskNotifier.NeedsAssignment);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task SavedFallResponseSpecialtyRuleIsReadBackAuditedAndAppliedToFallOffers(bool anySpecialty, int expectedOffers)
    {
        var w = new World();
        var selectedStaff = w.OnShiftStaff(checkedIn: true);
        var otherStaff = w.OnShiftStaff(checkedIn: true);
        var notCheckedIn = w.OnShiftStaff(checkedIn: false);
        var selectedSpecialty = w.Store.Values.OfType<UserAccount>().Single(u => u.UserId == selectedStaff).SpecialtyId!.Value;
        w.Store.Values.Add(new StaffSpecialty { SpecialtyId = selectedSpecialty, Code = "SPC-03", Name = "Janitor" });
        var adminUser = new MonitoringSetupTests.User("ADMIN");
        var rules = new TaskTypeSpecialtyRules(w.Store, adminUser, w.Clock);

        await rules.Save(w.FallResponseId, new(anySpecialty, anySpecialty ? [] : [selectedSpecialty]), default);

        var saved = Assert.Single(await rules.List(default));
        Assert.Equal(("TT-12", anySpecialty, false), (saved.Code, saved.AnySpecialty, saved.UsesDefault));
        Assert.Equal(anySpecialty ? (Guid?)null : selectedSpecialty, saved.RequiredSpecialtyId);
        Assert.Equal(anySpecialty ? Array.Empty<Guid>() : [selectedSpecialty], saved.SpecialtyIds);
        Assert.Empty(w.Store.Values.OfType<SystemSetting>());
        var audit = Assert.Single(w.Store.Values.OfType<AuditLog>(), a => a.Action == "UPDATE_TASK_TYPE_SPECIALTIES");
        Assert.Equal((w.FallResponseId, adminUser.UserId, "SUCCESS"), (audit.EntityId, audit.UserId, audit.ResultStatus));

        await w.Writer().Observe(w.Camera, w.Batch(3), w.Fall("FALLEN"), default);

        var task = Assert.Single(w.Store.Values.OfType<WorkTask>());
        Assert.Equal(TaskVerificationMode.Manual, task.VerificationMode);
        var offers = w.Store.Values.OfType<TaskOffer>().Where(o => o.TaskId == task.TaskId).ToArray();
        Assert.Equal(expectedOffers, offers.Length);
        Assert.Contains(offers, o => o.StaffUserId == selectedStaff);
        Assert.Equal(anySpecialty, offers.Any(o => o.StaffUserId == otherStaff));
        Assert.DoesNotContain(offers, o => o.StaffUserId == notCheckedIn);
    }

    [Fact]
    public async Task WithNobodyOnShiftTheOperatorIsToldThatNoOfferWasSent()
    {
        var w = new World();
        await w.Writer().Observe(w.Camera, w.Batch(3), w.Fall("FALLEN"), default);
        var notice = Assert.Single(w.Store.Values.OfType<Notification>(), n => n.NotificationType == TaskNotifier.NeedsAssignment);
        Assert.Contains("so no offer was sent", notice.Message);
        Assert.Empty(w.Store.Values.OfType<TaskOffer>());
    }

    [Fact]
    public async Task NothingIsCreatedWithoutSchemaForAnInactiveTypeAStaleZoneOrAnAlreadyEndedEpisode()
    {
        var w = new World();
        Assert.Equal(FallIncidentOutcome.Unavailable, (await w.Writer(schemaReady: false).Observe(w.Camera, w.Batch(1), w.Fall("FALLEN"), default)).Outcome);
        var stale = w.Fall("FALLEN") with { ConfigVersion = ConfigVersion.AddDays(-1) };
        Assert.Equal("CONFIGURATION_CHANGED", (await w.Writer().Observe(w.Camera, w.Batch(1), stale, default)).Reason);
        Assert.Equal("EPISODE_ALREADY_ENDED", (await w.Writer().Observe(w.Camera, w.Batch(1), w.Fall("CLEARED"), default)).Reason);
        w.Store.Values.OfType<IncidentType>().Single(t => t.Code == "FALLEN_PERSON").Status = "INACTIVE";
        Assert.Equal("INCIDENT_TYPE_INACTIVE", (await w.Writer().Observe(w.Camera, w.Batch(1), w.Fall("FALLEN"), default)).Reason);
        Assert.Empty(w.Store.Values.OfType<Incident>()); Assert.Empty(w.Store.Values.OfType<WorkTask>());
    }

    [Fact]
    public async Task AMissingSlaPolicyKeepsTheIncidentAndRaisesAConfigurationExceptionWithoutFallback()
    {
        var w = new World();
        w.Store.Values.RemoveAll(v => v is SlaPolicy);
        var result = await w.Writer().Observe(w.Camera, w.Batch(1), w.Fall("FALLEN"), default);

        Assert.Equal((FallIncidentOutcome.Created, "INCIDENT_SLA_POLICY_MISSING"), (result.Outcome, result.Reason));
        Assert.Equal("INCIDENT_SLA_POLICY_MISSING", Assert.Single(w.Store.Values.OfType<Incident>()).StatusReason);
        Assert.Empty(w.Store.Values.OfType<WorkTask>());
        Assert.Single(w.Store.Values.OfType<Notification>(), n => n.NotificationType == "INCIDENT_POLICY_EXCEPTION");
    }

    [Fact]
    public async Task EvidenceIsAttachedOnceAndTheBoardShowsTheCameraSource()
    {
        var w = new World(); var writer = w.Writer();
        var created = await writer.Observe(w.Camera, w.Batch(1), w.Fall("FALLEN"), default);
        await writer.AttachEvidence(created.IncidentId!.Value, "local:evidence-1", default);
        await writer.AttachEvidence(created.IncidentId!.Value, "local:evidence-2", default);
        Assert.Equal("local:evidence-1", Assert.Single(w.Store.Values.OfType<IncidentDetection>()).EvidenceUrl);

        var board = new IncidentActions(w.Store, new MonitoringSetupTests.User("OPERATOR"), w.Clock, new Evidence());
        var row = Assert.Single(await board.List(null, default));
        Assert.Equal(("AI_DETECTION", "FALLEN_PERSON"), (row.SourceType, row.IncidentTypeCode));
        Assert.NotNull(row.Detection);
        Assert.Equal((w.CameraId, "Aisle Cam", true), (row.Detection!.CameraId, row.Detection.CameraName, row.Detection.HasEvidence));
        Assert.True(Assert.Single(row.Tasks).IsMitigation);
        Assert.Equal("image/jpeg", (await board.Evidence(created.IncidentId!.Value, default)).ContentType);
    }

    [Fact]
    public async Task StaffCannotChooseTheAiOnlyIncidentType()
    {
        var w = new World();
        var notifier = new TaskNotifier(w.Store, w.Clock);
        var dispatch = new TaskDispatch(w.Store, new StaffRoster(w.Store, new StoreCalendar(StoreCalendar.Zone(null))), notifier,
            new TaskVerification(w.Store, w.Clock, notifier), w.Clock, new Schema(true));
        var staff = new StaffReportWork(w.Store, new MonitoringSetupTests.User("STAFF"), w.Clock, new Media(), new IncidentSlaPolicyService(w.Store, w.Clock),
            new StandaloneTaskSlaPolicyService(w.Store, w.Clock), notifier, dispatch);
        Assert.DoesNotContain(await staff.IncidentTypes(default), t => t.Code == "FALLEN_PERSON");
        var error = await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() => staff.Duplicates(w.ZoneId, "FALLEN_PERSON", default));
        Assert.Equal("INCIDENT_TYPE_NOT_STAFF_REPORTED", error.Code);
    }

    [Fact]
    public async Task DetectorFollowsCatalogueAcrossScopesAndDefaultsOff()
    {
        var w = new World();
        var admin = new MonitoringSetupTests.User("ADMIN");
        var catalog = new IncidentTypeCatalog(w.Store, admin);
        var type = w.Store.Values.OfType<IncidentType>().Single(x => x.Code == "FALLEN_PERSON");
        async Task<bool> Enabled() => (await new FallDetectionControl(new(), w.Store, admin, w.Clock).Get(default)).Enabled;
        await catalog.Delete(type.IncidentTypeId, default);
        Assert.False(await Enabled());
        await catalog.Update(type.IncidentTypeId, new(type.Name, null, false, "ACTIVE"), default);
        Assert.True(await Enabled());
        var tick = new FallDetectionSwitch();
        await new FallDetectionSettingsLoader(w.Store, tick).EnsureLoaded(default);
        Assert.True(tick.Enabled);
        await catalog.Delete(type.IncidentTypeId, default);
        Assert.False(await Enabled());
        w.Store.Values.Remove(type);
        Assert.False(await Enabled());
        var created = await catalog.Create(new("FALLEN_PERSON", type.Name, null, false), default);
        Assert.Equal("INACTIVE", created.Status);
        Assert.False(await Enabled());
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            new FallDetectionControl(new(), w.Store, new MonitoringSetupTests.User("STAFF"), w.Clock).Get(default))).Code);
    }

    [Fact]
    public async Task AdminSavesTheCriteriaAndTheyAreReloadedAfterARestart()
    {
        var w = new World();
        var fallSwitch = new FallDetectionSwitch(new FallDetectionParameters(5, 10, 50));
        var admin = new FallDetectionControl(fallSwitch, w.Store, new MonitoringSetupTests.User("ADMIN"), w.Clock);
        Assert.Equal((5, 10, 50), Criteria(await admin.Get(default)));

        Assert.Equal((2, 8, 40), Criteria(await admin.SetParameters(new(2, 8, 40), default)));
        Assert.Equal((2, 8, 40), (fallSwitch.Parameters.SustainSeconds, fallSwitch.Parameters.ClearSeconds, fallSwitch.Parameters.MinConfidencePercent));
        Assert.All(w.Store.Values.OfType<SystemSetting>(), s => Assert.Equal("INTEGER", s.ValueType));
        Assert.Equal(3, w.Store.Values.OfType<SystemSetting>().Count());
        Assert.Single(w.Store.Values.OfType<AuditLog>(), a => a.Action == "UPDATE_FALL_DETECTION_PARAMETERS");

        await admin.SetParameters(new(3, 8, 40), default);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            new FallDetectionControl(fallSwitch, w.Store, new MonitoringSetupTests.User("OPERATOR"), w.Clock).SetParameters(new(2, 8, 40), default))).Code);
        Assert.Equal(3, w.Store.Values.OfType<SystemSetting>().Count()); // updated in place

        var restarted = new FallDetectionSwitch(new FallDetectionParameters(5, 10, 50));
        await new FallDetectionSettingsLoader(w.Store, restarted).EnsureLoaded(default);
        Assert.Equal((3, 8, 40), (restarted.Parameters.SustainSeconds, restarted.Parameters.ClearSeconds, restarted.Parameters.MinConfidencePercent));

        Assert.Equal("FALL_PARAMETERS_INVALID", (await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            admin.SetParameters(new(0, 8, 40), default))).Code);
        Assert.Equal("FORBIDDEN", (await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() =>
            new FallDetectionControl(fallSwitch, w.Store, new MonitoringSetupTests.User("MANAGER"), w.Clock).SetParameters(new(2, 8, 40), default))).Code);
    }

    private static (int, int, int) Criteria(FallDetectionStatusView view) => (view.SustainSeconds, view.ClearSeconds, view.MinConfidencePercent);

    [Theory]
    [InlineData("SPILL", "SPILL_BROKEN_EQUIPMENT")]
    [InlineData("OBSTRUCTION", "PATHWAY_OBSTRUCTION")]
    public async Task HazardUsesExistingIncidentSlaMappingDispatchAndEpisode(string kind, string code)
    {
        var w = new World();
        var type = w.Store.Values.OfType<IncidentType>().Single(); type.Code = code; type.Name = kind;
        var rule = new MonitoringRuleSnapshot(Guid.NewGuid(), w.FallenTypeId, code, kind, kind, "", 0, 0, 5, 0, OutcomeType: "INCIDENT");
        var camera = w.Camera with { Zones = [w.Camera.Zones[0] with { Rules = [rule] }] };
        var hazard = new AiHazardObservation(w.ZoneId, w.ConfigId, ConfigVersion, w.EpisodeId, kind, kind, "ACTIVE", 0, 5000, .85,
            [.1, .2, .6, .7], AiVerdict: kind == "SPILL" ? "SPILL" : null);
        var eligible = w.OnShiftStaff(checkedIn: true);
        var writer = w.Writer();
        var created = await writer.Observe(camera, w.Batch(1), hazard, default);
        var repeated = await writer.Observe(camera, w.Batch(2), hazard, default);
        Assert.Equal(FallIncidentOutcome.Created, created.Outcome);
        Assert.Equal(FallIncidentOutcome.Existing, repeated.Outcome);
        var task = Assert.Single(w.Store.Values.OfType<WorkTask>());
        Assert.Equal(TaskVerificationMode.Manual, task.VerificationMode);
        Assert.Equal(created.IncidentId, task.IncidentId);
        Assert.Contains(w.Store.Values.OfType<TaskOffer>(), offer => offer.TaskId == task.TaskId && offer.StaffUserId == eligible);
        var otherEpisode = await writer.Observe(camera with { CameraId = Guid.NewGuid() }, w.Batch(2), hazard with { EpisodeId = Guid.NewGuid() }, default);
        Assert.Equal(FallIncidentOutcome.Duplicate, otherEpisode.Outcome);
        Assert.Single(w.Store.Values.OfType<WorkTask>());
        Assert.Null(Assert.Single(w.Store.Values.OfType<IncidentDetection>()).TrackId);
        await writer.Observe(camera, w.Batch(3), hazard with { State = "CLEARED", EndReason = "SOURCE_RESET" }, default);
        Assert.Null(w.Store.Values.OfType<IncidentDetection>().Single().EndedAt);
        await writer.Observe(camera, w.Batch(4), hazard with { State = "CLEARED", EndReason = "RECOVERED" }, default);
        Assert.NotNull(w.Store.Values.OfType<IncidentDetection>().Single().EndedAt);
        Assert.Null(w.Store.Values.OfType<Incident>().Single().ClosedAt);
        Assert.Empty(w.Store.Values.OfType<OperationalEvent>());
    }
    [Fact]
    public async Task UnverifiedFloorChangeCannotCreateAnIncident()
    {
        var w = new World();
        var hazard = new AiHazardObservation(w.ZoneId, w.ConfigId, ConfigVersion, w.EpisodeId, "FLOOR_CHANGE", "floor", "ACTIVE", 0, 5000, .85, [.1,.2,.6,.7]);
        var result = await w.Writer().Observe(w.Camera, w.Batch(1), hazard, default);
        Assert.Equal(FallIncidentOutcome.Ignored, result.Outcome);
        Assert.Empty(w.Store.Values.OfType<Incident>());
    }

    private sealed class World
    {
        public readonly MonitoringSetupTests.MemoryStore Store = new();
        public readonly StaffTaskTests.Clock Clock = new() { UtcNow = Now };
        public readonly Guid CameraId = Guid.NewGuid(), ZoneId = Guid.NewGuid(), ConfigId = Guid.NewGuid(), SessionId = Guid.NewGuid(),
            EpisodeId = Guid.NewGuid(), FallenTypeId = Guid.NewGuid(), FallResponseId = Guid.NewGuid(), OperatorId = Guid.NewGuid();
        public readonly MonitoringCameraSnapshot Camera;

        public World()
        {
            var operatorRole = Guid.NewGuid();
            Store.Values.Add(new Role { RoleId = operatorRole, Name = "OPERATOR" });
            Store.Values.Add(new UserAccount { UserId = OperatorId, RoleId = operatorRole, Status = "ACTIVE" });
            Store.Values.Add(new Camera { CameraId = CameraId, Name = "Aisle Cam" });
            Store.Values.Add(new Zone { ZoneId = ZoneId, Name = "Beverage Aisle", Status = "ACTIVE" });
            Store.Values.Add(new IncidentTypeTaskType { IncidentTypeId = FallenTypeId, TaskTypeId = FallResponseId });
            Store.Values.Add(new IncidentType { IncidentTypeId = FallenTypeId, Code = "FALLEN_PERSON", Name = "Fallen Person", Status = "ACTIVE" });
            Store.Values.Add(new TaskType { TaskTypeId = FallResponseId, Code = "TT-12", Name = "Respond to Fallen Person", SourceCategory = "Safety Hazards",
                RequiredSpecialtyId = null });
            Store.Values.Add(new SlaPolicy { PolicyId = Guid.NewGuid(), ProblemDomain = "INCIDENT", IncidentTypeId = FallenTypeId, IsEnabled = true, Version = 1,
                PriorityCode = "CRITICAL", ResponseTargetSec = 60, ResolutionTargetSec = 900, OfferTimeoutSec = 20, WarningPercent = 80 });
            Camera = new MonitoringCameraSnapshot(CameraId, new CameraConnection(), "fingerprint",
                [new MonitoringZoneSnapshot(ZoneId, "Beverage Aisle", ConfigId, ConfigVersion, [], 0.5m, [])]);
        }

        /// <summary>A Floor Staff member (not a Security Guard) on today's 14:00–18:00 shift in the fall Zone.</summary>
        public Guid OnShiftStaff(bool checkedIn)
        {
            var staffRole = Store.Values.OfType<Role>().SingleOrDefault(r => r.Name == "STAFF") ?? new Role { RoleId = Guid.NewGuid(), Name = "STAFF" };
            if (!Store.Values.Contains(staffRole)) Store.Values.Add(staffRole);
            var shift = Store.Values.OfType<Shift>().SingleOrDefault() ?? new Shift { ShiftId = Guid.NewGuid(), Name = "Afternoon", StartTime = new(14, 0), EndTime = new(18, 0) };
            if (!Store.Values.Contains(shift)) Store.Values.Add(shift);
            var user = new UserAccount { UserId = Guid.NewGuid(), RoleId = staffRole.RoleId, FullName = "Floor Staff", Status = "ACTIVE", SpecialtyId = Guid.NewGuid() };
            var assignment = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = user.UserId, ShiftId = shift.ShiftId,
                WorkDate = new(2026, 12, 3), Status = ShiftAssignmentStatus.Scheduled, CheckInAt = checkedIn ? Now.AddHours(-1) : null };
            Store.Values.AddRange([user, assignment, new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(),
                ShiftAssignmentId = assignment.ShiftAssignmentId, ZoneId = ZoneId, Status = "ACTIVE", AssignedAt = Now.AddHours(-2) }]);
            return user.UserId;
        }

        public FallenPersonIncidents Writer(bool schemaReady = true)
        {
            var notifier = new TaskNotifier(Store, Clock);
            var dispatch = new TaskDispatch(Store, new StaffRoster(Store, new StoreCalendar(StoreCalendar.Zone(null))), notifier,
                new TaskVerification(Store, Clock, notifier), Clock, new Schema(true));
            return new FallenPersonIncidents(Store, Clock, new IncidentSlaPolicyService(Store, Clock), dispatch, notifier, new Schema(schemaReady));
        }

        public AiMeasurementBatch Batch(long sequence, DateTime? capturedAt = null)
            => new(1, SessionId, Guid.NewGuid(), sequence, capturedAt ?? Now, 15_000, "fingerprint", []);

        public AiFallObservation Fall(string state, Guid? episode = null)
            => new(ZoneId, ConfigId, ConfigVersion, episode ?? EpisodeId, 7, state, 10_000, 0.87654, "POSE", [0.4, 0.6, 0.7, 0.75]);
    }

    private sealed class Schema(bool ready) : ITaskSchema, IFallDetectionSchema
    {
        public Task<bool> Ready(CancellationToken ct) => Task.FromResult(ready);
    }

    private sealed class Evidence : ITaskEvidenceStorage
    {
        public Task<StoredEvidence> Save(Guid id, Stream content, string name, string type, long length, CancellationToken ct)
            => Task.FromResult(new StoredEvidence("local:evidence", type));
        public Task<EvidenceFile?> Open(Guid id, string token, CancellationToken ct)
            => Task.FromResult<EvidenceFile?>(new EvidenceFile(Stream.Null, "image/jpeg"));
        public Task Delete(Guid id, string token, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Media : IStaffReportMediaStorage
    {
        public Task<StoredEvidence> Save(Guid id, Stream content, string name, string type, long length, CancellationToken ct)
            => Task.FromResult(new StoredEvidence("cld1:test", type));
        public Task<EvidenceFile?> Open(Guid id, string key, CancellationToken ct) => Task.FromResult<EvidenceFile?>(null);
        public Task Delete(Guid id, string key, CancellationToken ct) => Task.CompletedTask;
    }
}
