using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
namespace Supermarket.Tests;

public sealed class MonitoringIncidentWriterTests
{
    [Fact]
    public async Task OpensUpdatesEscalatesClearsAndReopensOneEpisodePerKey()
    {
        var store=new MonitoringSetupTests.MemoryStore(); var reader=new Current(); var queries=new Queries(); var clock=new Clock();
        var writer=new MonitoringIncidentWriter(store,reader,clock,new EventHistory(store));
        var eventTypeId=Guid.NewGuid();
        var rule=new MonitoringRuleSnapshot(Guid.NewGuid(),Guid.NewGuid(),"OVERCROWDING_CONGESTION","Crowding","PEOPLE_COUNT","PEOPLE",1,2,1,0,eventTypeId,"CONGESTION",1);
        var zone=new MonitoringZoneSnapshot(Guid.NewGuid(),"ROI",Guid.NewGuid(),clock.UtcNow,[],.5m,[rule]);
        var snapshot=new MonitoringCameraSnapshot(Guid.NewGuid(),new(),"f",[zone]);
        var session=Guid.NewGuid(); var continuity=Guid.NewGuid();
        IncidentObservationCommand Command(long seq,int count,string? severity,bool clear=false)=>new(snapshot,zone,rule,
            new(1,session,continuity,seq,clock.UtcNow.AddSeconds(seq),seq*1000,"f",[new(zone.ZoneId,zone.ConfigId,zone.ConfigVersion,count,0)]),
            new(zone.ZoneId,zone.ConfigId,zone.ConfigVersion,count,0),new(new(),severity,1000,0,clear?"RECOVERY_SUSTAINED":"THRESHOLD_SUSTAINED",true,clear),true);

        var first=Command(1,1,"WARNING");
        var opened=await writer.Apply(first,default);
        Assert.Equal("WARNING",opened.EvidencePriority);
        var episode=Assert.Single(store.Values.OfType<OperationalEvent>());
        Assert.Equal(opened.OperationalEventId,episode.EventId); Assert.Equal("ACTIVE",episode.Status); Assert.Equal("WARNING",episode.Priority);
        Assert.Equal(eventTypeId,episode.EventTypeId); Assert.Null(episode.ClearedAt);
        var replay=await writer.Apply(first,default);
        Assert.True(replay.Idempotent); Assert.Null(replay.EvidencePriority); Assert.Single(store.Values.OfType<OperationalEvent>());
        var evidence=new OperationalEventEvidence(store,new MonitoringSetupTests.User("OPERATOR"),new NoFiles());
        Assert.True(await evidence.Attach(episode.EventId,new("WARNING",snapshot.CameraId,session,1,first.Batch.CapturedAt,"test-token"),default));

        Assert.Equal("CRITICAL",(await writer.Apply(Command(2,3,"CRITICAL"),default)).EvidencePriority);
        Assert.Single(OperationalEventEvidence.Read(episode.MetadataJson));
        episode=Assert.Single(store.Values.OfType<OperationalEvent>()); Assert.Equal("CRITICAL",episode.Priority); Assert.Equal(3,episode.MetricValue);
        await writer.Apply(Command(3,0,null),default);
        episode=Assert.Single(store.Values.OfType<OperationalEvent>()); Assert.Null(episode.ClearedAt); Assert.Equal(0,episode.MetricValue);
        await writer.Apply(Command(4,0,null,true),default);
        episode=Assert.Single(store.Values.OfType<OperationalEvent>()); Assert.Equal("CLEARED",episode.Status); Assert.NotNull(episode.ClearedAt);
        Assert.Single(OperationalEventEvidence.Read(episode.MetadataJson));

        await writer.Apply(Command(5,2,"WARNING"),default);
        Assert.Equal(2,store.Values.OfType<OperationalEvent>().Count()); Assert.Single(store.Values.OfType<OperationalEvent>(),e=>e.ClearedAt is null);
        Assert.Empty(store.Values.OfType<Incident>());
        reader.Valid=false;
        Assert.True((await writer.Apply(Command(6,3,"CRITICAL"),default)).Stale); Assert.Equal(2,store.Values.OfType<OperationalEvent>().Count());
    }

    private sealed class NoFiles:ITaskEvidenceStorage
    {
        public Task<StoredEvidence> Save(Guid id,Stream content,string name,string type,long length,CancellationToken ct)=>throw new NotSupportedException();
        public Task<EvidenceFile?> Open(Guid id,string token,CancellationToken ct)=>Task.FromResult<EvidenceFile?>(null);
        public Task Delete(Guid id,string token,CancellationToken ct)=>Task.CompletedTask;
    }

    [Fact]
    public async Task OperationalEventOutcomeNeverCreatesIncident()
    {
        var store=new MonitoringSetupTests.MemoryStore(); var clock=new Clock(); var queries=new Queries { Ended=clock.UtcNow.AddSeconds(-5) };
        var writer=new MonitoringIncidentWriter(store,new Current(),clock,new EventHistory(store)); var eventTypeId=Guid.NewGuid();
        var zone=new MonitoringZoneSnapshot(Guid.NewGuid(),"ROI",Guid.NewGuid(),clock.UtcNow,[],.5m,[]);
        var rule=new MonitoringRuleSnapshot(Guid.NewGuid(),Guid.NewGuid(),"LONG_QUEUE","Queue","QUEUE_LENGTH","PEOPLE",1,2,1,10,eventTypeId,"LONG_QUEUE",1);
        var snapshot=new MonitoringCameraSnapshot(Guid.NewGuid(),new(),"f",[zone]);
        var measurement=new AiZoneMeasurement(zone.ZoneId,zone.ConfigId,zone.ConfigVersion,3,2);
        var command=new IncidentObservationCommand(snapshot,zone,rule,new(1,Guid.NewGuid(),Guid.NewGuid(),1,clock.UtcNow,1000,"f",[measurement]),measurement,new(new(),"WARNING",1000,0,"THRESHOLD_SUSTAINED"),true);
        var result=await writer.Apply(command,default);
        Assert.Equal("THRESHOLD_SUSTAINED",result.Reason); Assert.Equal(0,result.CooldownRemainingSec); Assert.Empty(store.Values.OfType<Incident>());
        var episode=Assert.Single(store.Values.OfType<OperationalEvent>()); Assert.Equal("ACTIVE",episode.Status);
    }

    [Fact]
    public async Task LegacyIncidentOutcomeIsRejectedWithoutPersisting()
    {
        var store = new MonitoringSetupTests.MemoryStore(); var clock = new Clock();
        var writer = new MonitoringIncidentWriter(store, new Current(), clock,new EventHistory(store));
        var rule = new MonitoringRuleSnapshot(Guid.NewGuid(), Guid.NewGuid(), "SAFETY_HAZARD", "Safety hazard", "HAZARD", "BOOLEAN", 0, 1, 0, 10,
            Guid.Empty, "", 60, "INCIDENT");
        var zone = new MonitoringZoneSnapshot(Guid.NewGuid(), "ROI", Guid.NewGuid(), clock.UtcNow, [], .5m, [rule]);
        var snapshot = new MonitoringCameraSnapshot(Guid.NewGuid(), new(), "f", [zone]);
        var measurement = new AiZoneMeasurement(zone.ZoneId, zone.ConfigId, zone.ConfigVersion, 1, 0);
        var error = await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(() => writer.Apply(new(snapshot, zone, rule,
            new(1, Guid.NewGuid(), Guid.NewGuid(), 1, clock.UtcNow, 0, "f", [measurement]), measurement,
            new(new(), "CRITICAL", 0, 0, "THRESHOLD_SUSTAINED"), true), default));
        Assert.Equal("MONITORING_OUTCOME_INVALID", error.Code);
        Assert.Empty(store.Values.OfType<Incident>());
        Assert.Empty(store.Values.OfType<OperationalEvent>());
    }

    [Fact]
    public async Task SameCameraAndTypeInTwoZonesCreateIndependentEpisodes()
    {
        var store=new MonitoringSetupTests.MemoryStore(); var clock=new Clock(); var writer=new MonitoringIncidentWriter(store,new Current(),clock,new EventHistory(store));
        var cameraId=Guid.NewGuid(); var eventTypeId=Guid.NewGuid(); var incidentTypeId=Guid.NewGuid();
        var rule=new MonitoringRuleSnapshot(Guid.NewGuid(),incidentTypeId,"OVERCROWDING_CONGESTION","Crowding","PEOPLE_COUNT","PEOPLE",1,2,0,10,eventTypeId,"CONGESTION",1);
        var zones=new[] { Zone("A"),Zone("B") }; var snapshot=new MonitoringCameraSnapshot(cameraId,new(),"f",zones);
        foreach(var zone in zones)
        {
            var measurement=new AiZoneMeasurement(zone.ZoneId,zone.ConfigId,zone.ConfigVersion,3,0);
            await writer.Apply(new(snapshot,zone,rule,new(1,Guid.NewGuid(),Guid.NewGuid(),1,clock.UtcNow,0,"f",[measurement]),measurement,
                new(new(),"CRITICAL",0,0,"THRESHOLD_SUSTAINED"),true),default);
        }
        var episodes=store.Values.OfType<OperationalEvent>().ToArray(); Assert.Equal(2,episodes.Length); Assert.Equal(2,episodes.Select(e=>e.ZoneId).Distinct().Count());
        Assert.All(episodes,e=>Assert.Equal(cameraId,e.CameraId)); Assert.All(episodes,e=>Assert.Equal(eventTypeId,e.EventTypeId));
        MonitoringZoneSnapshot Zone(string name)=>new(Guid.NewGuid(),name,Guid.NewGuid(),clock.UtcNow,[],.5m,[rule]);
    }

    [Theory]
    [InlineData(9_999, true)]
    [InlineData(10_000, false)]
    public async Task CooldownSurvivesWriterRestartAndExpiresAtExactBoundary(int elapsedMs, bool suppressed)
    {
        var w = new CooldownWorld();
        w.Store.Values.Add(w.Ended(w.Rule.RuleId, w.Zone.ZoneId));
        w.Clock.UtcNow = w.EndedAt.AddMilliseconds(elapsedMs);
        var result = await w.Writer().Apply(w.Command(1, "CRITICAL"), default);
        Assert.Equal(suppressed ? "COOLDOWN" : "THRESHOLD_SUSTAINED", result.Reason);
        Assert.Equal(suppressed ? .001m : 0m, result.CooldownRemainingSec);
        Assert.Equal(suppressed ? 1 : 2, w.Store.Values.OfType<OperationalEvent>().Count());
        Assert.Equal(suppressed ? 0 : 1, w.Responder.RaisedCount);
        if (suppressed)
        {
            Assert.Null(result.OperationalEventId);
            Assert.Null(result.EvidencePriority);
            w.Clock.UtcNow = w.EndedAt.AddSeconds(10);
            // A new writer still consults persisted episode history, not a process-local timer.
            var reopened = await w.Writer().Apply(w.Command(2, "CRITICAL"), default);
            Assert.NotNull(reopened.OperationalEventId);
            Assert.Equal(2, w.Store.Values.OfType<OperationalEvent>().Count());
            Assert.Equal(1, w.Responder.RaisedCount);
        }
    }

    /// <summary>Report 5 IT-FE03-011 / IT-FE04-003: the configured 30-second cooldown blocks a new episode until exactly 30 s after the clear.</summary>
    [Theory]
    [InlineData(29_999, true)]
    [InlineData(30_000, false)]
    public async Task ThirtySecondCooldownBlocksANewEpisodeUntilItsExactBoundary(int elapsedMs, bool suppressed)
    {
        var w = new CooldownWorld(cooldownSec: 30);
        var cleared = w.Ended(w.Rule.RuleId, w.Zone.ZoneId);
        w.Store.Values.Add(cleared);
        w.Clock.UtcNow = w.EndedAt.AddMilliseconds(elapsedMs);
        var result = await w.Writer().Apply(w.Command(1, "CRITICAL"), default);
        Assert.Equal(suppressed ? "COOLDOWN" : "THRESHOLD_SUSTAINED", result.Reason);
        Assert.Equal(suppressed ? 1 : 2, w.Store.Values.OfType<OperationalEvent>().Count());
        Assert.Equal(suppressed ? 0 : 1, w.Responder.RaisedCount);
        // The cleared historical episode is never rewritten.
        Assert.Equal("CLEARED", cleared.Status);
        Assert.Equal(w.EndedAt, cleared.ClearedAt);
    }

    /// <summary>Report 5 IT-FE03-009: a CRITICAL qualification from a clean state opens one CRITICAL episode without a WARNING first, and repeats do not duplicate it.</summary>
    [Fact]
    public async Task DirectCriticalQualificationOpensOneEpisodeWithoutAPriorWarning()
    {
        var w = new CooldownWorld();
        var first = await w.Writer().Apply(w.Command(1, "CRITICAL"), default);
        var episode = Assert.Single(w.Store.Values.OfType<OperationalEvent>());
        Assert.Equal(first.OperationalEventId, episode.EventId);
        Assert.Equal("CRITICAL", episode.Priority);
        Assert.Equal("ACTIVE", episode.Status);
        Assert.Equal(1, w.Responder.RaisedCount);
        w.Clock.UtcNow = w.Clock.UtcNow.AddSeconds(2);
        await w.Writer().Apply(w.Command(2, "CRITICAL"), default);
        w.Clock.UtcNow = w.Clock.UtcNow.AddSeconds(2);
        await w.Writer().Apply(w.Command(3, "CRITICAL"), default);
        Assert.Single(w.Store.Values.OfType<OperationalEvent>());
        Assert.Equal(1, w.Responder.RaisedCount);
    }

    [Fact]
    public async Task CooldownUsesLatestClearOnlyForTheSameRuleAndZone()
    {
        var w = new CooldownWorld();
        w.Store.Values.Add(w.Ended(w.Rule.RuleId, w.Zone.ZoneId, w.EndedAt.AddSeconds(-20)));
        w.Store.Values.Add(w.Ended(w.Rule.RuleId, Guid.NewGuid()));
        w.Store.Values.Add(w.Ended(Guid.NewGuid(), w.Zone.ZoneId));
        var result = await w.Writer().Apply(w.Command(1, "WARNING"), default);
        Assert.NotNull(result.OperationalEventId);
        Assert.Equal(1, w.Responder.RaisedCount);
    }

    [Fact]
    public async Task CooldownDoesNotBlockOpenEpisodeEscalationOrDisabledCooldown()
    {
        var w = new CooldownWorld();
        var cleared = w.Ended(w.Rule.RuleId, w.Zone.ZoneId);
        w.Store.Values.Add(cleared);
        var initial = w.Command(1, "WARNING");
        await w.Writer().Apply(initial with { Rule = w.Rule with { CooldownSec = 0 } }, default);
        var active = Assert.Single(w.Store.Values.OfType<OperationalEvent>(), e => e.ClearedAt is null);
        var escalated = await w.Writer().Apply(w.Command(2, "CRITICAL"), default);
        Assert.Equal(active.EventId, escalated.OperationalEventId);
        Assert.Equal("CRITICAL", active.Priority);
        Assert.Equal(2, w.Store.Values.OfType<OperationalEvent>().Count());
        Assert.Equal(2, w.Responder.RaisedCount);
    }

    [Fact]
    public async Task ExpiredCooldownStillRequiresAQualifiedObservation()
    {
        var w = new CooldownWorld();
        w.Store.Values.Add(w.Ended(w.Rule.RuleId, w.Zone.ZoneId));
        w.Clock.UtcNow = w.EndedAt.AddSeconds(10);
        var command = w.Command(1, "WARNING");
        await w.Writer().Apply(command with { Evaluation = command.Evaluation with { EligibleSeverity = null } }, default);
        Assert.Single(w.Store.Values.OfType<OperationalEvent>());
        Assert.Equal(0, w.Responder.RaisedCount);
    }

    private sealed class MutableClock : IClock { public DateTime UtcNow { get; set; } }
    private sealed class RecordingResponder : IOperationalEventResponder
    {
        public int RaisedCount;
        public Task Raised(OperationalEvent ev, string? previousPriority, CancellationToken ct) { RaisedCount++; return Task.CompletedTask; }
        public Task Cleared(OperationalEvent ev, CancellationToken ct) => Task.CompletedTask;
    }
    private sealed class CooldownWorld
    {
        public readonly MonitoringSetupTests.MemoryStore Store = new();
        public readonly DateTime EndedAt = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        public readonly MutableClock Clock = new();
        public readonly RecordingResponder Responder = new();
        public readonly MonitoringRuleSnapshot Rule;
        public readonly MonitoringZoneSnapshot Zone;
        private readonly Guid session = Guid.NewGuid();
        public CooldownWorld(int cooldownSec = 10)
        {
            Rule = new(Guid.NewGuid(), null, "CONGESTION", "Congestion", "PEOPLE_COUNT", "PEOPLE", 1, 2, 1, cooldownSec, Guid.NewGuid(), "CONGESTION", 1);
            Clock.UtcNow = EndedAt;
            Zone = new(Guid.NewGuid(), "Beverage", Guid.NewGuid(), EndedAt, [], .5m, [Rule]);
        }
        public MonitoringIncidentWriter Writer() => new(Store, new Current(), Clock, new EventHistory(Store), Responder);
        public OperationalEvent Ended(Guid rule, Guid zone, DateTime? at = null) => new()
        {
            EventId = Guid.NewGuid(), RuleId = rule, ZoneId = zone, EventTypeId = Rule.EventTypeId!.Value,
            Status = "CLEARED", Priority = "WARNING", ClearedAt = at ?? EndedAt
        };
        public IncidentObservationCommand Command(long sequence, string severity)
        {
            var m = new AiZoneMeasurement(Zone.ZoneId, Zone.ConfigId, Zone.ConfigVersion, 3, 0);
            return new(new(Guid.NewGuid(), new(), "f", [Zone]), Zone, Rule,
                new(1, session, session, sequence, Clock.UtcNow, sequence * 1000, "f", [m]), m,
                new(new(), severity, 1000, 1000, "THRESHOLD_SUSTAINED"), true);
        }
    }

    internal sealed class EventHistory(ISetupStore store) : ICheckoutEventHistory
    {
        public async Task<DateTime?> LatestClearedAt(Guid ruleId, Guid zoneId, CancellationToken ct)
            => (await store.List<OperationalEvent>(e => e.RuleId == ruleId && e.ZoneId == zoneId && e.ClearedAt != null, ct))
                .Select(e => e.ClearedAt).Max();
    }

    private sealed class Clock:IClock { public DateTime UtcNow=>new(2026,10,3,0,0,0,DateTimeKind.Utc); }
    private sealed class Current:IMonitoringSnapshotReader
    { public bool Valid=true; public Task<MonitoringCameraSnapshot[]> ReadAll(CancellationToken ct)=>Task.FromResult(Array.Empty<MonitoringCameraSnapshot>()); public Task<bool> IsCurrent(MonitoringCameraSnapshot s,Guid z,CancellationToken ct)=>Task.FromResult(Valid); }
    private sealed class Queries:IMonitoringIncidentQueries
    {
        public DateTime? Ended;
        public Task EnsureSchema(CancellationToken ct)=>Task.CompletedTask;
        public Task<DateTime?> LatestEndedAt(Guid zone,Guid type,CancellationToken ct)=>Task.FromResult(Ended);
        public Task<IncidentFeedView> PageForCamera(Guid camera,IncidentFeedQuery q,CancellationToken ct)=>throw new NotSupportedException();
    }
}
