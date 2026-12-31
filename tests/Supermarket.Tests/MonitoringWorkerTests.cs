using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Monitoring;
using Xunit;
namespace Supermarket.Tests;
public sealed class MonitoringWorkerTests
{
    [Fact]
    public async Task CongestionDividesPeopleByAreaForThresholdsAndEvidence()
    {
        var h = new MonitoringSetupTests.Harness();
        h.AddCongestionRule();
        h.Zone.AreaM2 = 6;
        h.Configuration.Status = "ACTIVE";
        var rule = Assert.Single(h.Store.Values.OfType<MonitoringRule>());
        rule.WarningThreshold = .60m;
        rule.CriticalThreshold = 1m;
        rule.ParametersJson = RuleHysteresis.Merge(rule.ParametersJson, .50m, .90m);
        rule.SustainSec = 1;
        rule.ClearDurationSec = 1;
        var clock = new Clock();
        var ai = new AiFake();
        using var provider = Services(h.Store, clock, ai, new Queries()).BuildServiceProvider();
        var coordinator = new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new MonitoringWorkerOptions()), clock);
        var snapshot = Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default));
        var zone = Assert.Single(snapshot.Zones);

        async Task Observe(long seq, int people)
        {
            ai.Batches.Add(new(1, ai.Session, ai.Epoch, seq, clock.UtcNow, (seq - 1) * 1000,
                snapshot.Fingerprint, [new(zone.ZoneId, zone.ConfigId, zone.ConfigVersion, people, 0)]));
            await coordinator.Tick(default);
        }

        await Observe(1, 3);
        await Observe(2, 3);
        Assert.Empty(h.Store.Values.OfType<OperationalEvent>());
        Assert.Equal(.5m, Assert.Single(Assert.Single(coordinator.Get(h.Camera.CameraId)!.Zones).Rules).MetricValue);
        await Observe(3, 4);
        await Observe(4, 4);
        var opened = Assert.Single(h.Store.Values.OfType<OperationalEvent>());
        Assert.Equal("WARNING", opened.Priority);
        // Four decimals, as the database keeps: the metadata metric must match it for automatic verification.
        Assert.Equal(.6667m, opened.MetricValue);
        await Observe(5, 7);
        await Observe(6, 7);
        var escalated = Assert.Single(h.Store.Values.OfType<OperationalEvent>());
        Assert.Equal(opened.EventId, escalated.EventId);
        Assert.Equal("CRITICAL", escalated.Priority);
        Assert.Equal(1.1667m, escalated.MetricValue);
        using var evidence = System.Text.Json.JsonDocument.Parse(escalated.MetadataJson!);
        Assert.Equal(1.1667m, evidence.RootElement.GetProperty("metric").GetDecimal());
        Assert.Equal(6m, evidence.RootElement.GetProperty("areaM2").GetDecimal());
        Assert.Equal(7, evidence.RootElement.GetProperty("peopleCount").GetInt32());
        Assert.Equal("CROWD_DENSITY", evidence.RootElement.GetProperty("measurementMode").GetString());
        Assert.Equal("PEOPLE_PER_M2", evidence.RootElement.GetProperty("thresholdUnit").GetString());
        await Observe(7, 1);
        await Observe(8, 1);
        Assert.Equal("CLEARED", Assert.Single(h.Store.Values.OfType<OperationalEvent>()).Status);
        await coordinator.Shutdown(default);
    }

    [Fact]
    public async Task ActiveWithoutViewerProcessesEveryFrameAndStopLastZoneReleasesOwner()
    {
        var h=new MonitoringSetupTests.Harness(); h.AddCongestionRule();
        h.Store.Values.OfType<MonitoringRule>().Single().ParametersJson="{}";
        h.Store.Values.OfType<MonitoringRule>().Single().SustainSec=1;
        h.Configuration.Status="ACTIVE"; var clock=new Clock(); var ai=new AiFake();
        using var provider=Services(h.Store,clock,ai,new Queries()).BuildServiceProvider();
        var coordinator=new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),Options.Create(new MonitoringWorkerOptions()),clock);
        var snapshot=Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default));
        var z=Assert.Single(snapshot.Zones);
        AiMeasurementBatch Batch(long seq,long ms,int people)=>new(1,ai.Session,ai.Epoch,seq,clock.UtcNow,ms,snapshot.Fingerprint,[new(z.ZoneId,z.ConfigId,z.ConfigVersion,people,0)]);
        ai.Batches=[Batch(1,0,3),Batch(2,1000,0),Batch(3,2000,3)];
        await coordinator.Tick(default);
        Assert.Empty(h.Store.Values.OfType<Incident>()); Assert.Equal(1,ai.Starts);
        // Low observation between highs must not be skipped by a latest-only poll.
        ai.Batches.Add(Batch(4,3000,3));
        await coordinator.Tick(default);
        Assert.Empty(h.Store.Values.OfType<Incident>()); Assert.Single(h.Store.Values.OfType<OperationalEvent>());
        var runtimeZone = Assert.Single(coordinator.Get(h.Camera.CameraId)!.Zones);
        Assert.Equal(1m, runtimeZone.AreaM2);
        Assert.Equal(3m, Assert.Single(runtimeZone.Rules).MetricValue);
        Assert.Equal("RUNNING",coordinator.Get(h.Camera.CameraId)!.State);
        h.Configuration.Status="INACTIVE";
        await coordinator.Tick(default); Assert.Equal(1,ai.Stops); Assert.False(coordinator.IsMonitoringOwned(h.Camera.CameraId));
    }
    [Fact]
    public async Task MissingMeasurementsNeverClearAnOpenEvent()
    {
        var h=new MonitoringSetupTests.Harness();h.AddRule();h.Configuration.Status="ACTIVE";
        Assert.Single(h.Store.Values.OfType<MonitoringRule>()).SustainSec=1;
        var clock=new Clock();var ai=new AiFake();using var provider=Services(h.Store,clock,ai,new Queries()).BuildServiceProvider();
        var coordinator=new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),Options.Create(new MonitoringWorkerOptions()),clock);
        var snapshot=Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default));var z=snapshot.Zones[0];
        AiMeasurementBatch Batch(long seq,long ms)=>new(1,ai.Session,ai.Epoch,seq,clock.UtcNow,ms,snapshot.Fingerprint,[new(z.ZoneId,z.ConfigId,z.ConfigVersion,5,5)]);
        ai.Batches=[Batch(1,0),Batch(2,1000)];await coordinator.Tick(default);
        var active=Assert.Single(h.Store.Values.OfType<OperationalEvent>());Assert.Equal("ACTIVE",active.Status);
        clock.UtcNow=clock.UtcNow.AddSeconds(30);ai.Batches=[];await coordinator.Tick(default);
        Assert.Null(active.ClearedAt);Assert.Equal("ACTIVE",active.Status);
        ai.FailRead=true;await coordinator.Tick(default);
        Assert.Single(h.Store.Values.OfType<OperationalEvent>());Assert.Null(active.ClearedAt);
        await coordinator.Shutdown(default);
    }

    [Fact]
    public async Task CompletedDrainsOnceAndTransportFailureDoesNotAdvanceCursor()
    {
        var h=new MonitoringSetupTests.Harness(); h.AddRule(); h.Configuration.Status="ACTIVE";
        var clock=new Clock(); var ai=new AiFake(); using var provider=Services(h.Store,clock,ai,new Queries()).BuildServiceProvider();
        var coordinator=new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),Options.Create(new MonitoringWorkerOptions()),clock);
        var snapshot=Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default)); var z=snapshot.Zones[0];
        ai.Batches=[new(1,ai.Session,ai.Epoch,1,clock.UtcNow,0,snapshot.Fingerprint,[new(z.ZoneId,z.ConfigId,z.ConfigVersion,2,0)])];
        ai.FailRead=true; await coordinator.Tick(default); Assert.Empty(h.Store.Values.OfType<OperationalEvent>());
        clock.UtcNow=clock.UtcNow.AddSeconds(2); ai.FailRead=false; ai.State="COMPLETED";
        await coordinator.Tick(default); await coordinator.Tick(default);
        Assert.Empty(h.Store.Values.OfType<OperationalEvent>()); Assert.Equal("COMPLETED",coordinator.Get(h.Camera.CameraId)!.State);
        Assert.Equal(1,ai.Starts); await coordinator.Shutdown(default);
    }
    [Theory]
    [InlineData("RECORDED", 1)]
    [InlineData("LIVE", 0)]
    public async Task FinishedVideoSavesItsUnfinishedTrafficIntervalOnce(string source, int saves)
    {
        var h = new MonitoringSetupTests.Harness(); h.AddRule(); h.Configuration.Status = "ACTIVE";
        var video = h.Store.Values.OfType<CameraConnection>().Single();
        if (source == "RECORDED") (video.SourceType, video.Protocol, video.StreamUri, video.SnapshotUri) = (source, "FILE", "file:///videos/demo.mp4", null);
        var clock = new Clock(); var ai = new AiFake { State = "COMPLETED" }; var sql = new SqlLog();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var provider = Services(h.Store, clock, ai, new Queries())
            .AddDbContext<Supermarket.Infrastructure.Persistence.Scaffolded.AppDbContext>(o => o.UseSqlite(connection).AddInterceptors(sql)).BuildServiceProvider();
        var coordinator = new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MonitoringWorkerOptions()), clock);
        var snapshot = Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default)); var z = snapshot.Zones[0];
        ai.Batches = [new(1, ai.Session, ai.Epoch, 1, clock.UtcNow, 0, snapshot.Fingerprint, [new(z.ZoneId, z.ConfigId, z.ConfigVersion, 2, 0)])];
        await coordinator.Tick(default); await coordinator.Tick(default); await coordinator.Shutdown(default);
        Assert.Equal(saves, sql.Traffic);
    }
    /// <summary>Counts the traffic saves only; the SQL Server statement itself is covered by the SQL integration tests.</summary>
    private sealed class SqlLog : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Traffic;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData data, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("TrafficMetricBucket")) Traffic++;
            return ValueTask.FromResult(Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>.SuppressWithResult(1));
        }
    }
    private static ServiceCollection Services(ISetupStore store,IClock clock,IAiMonitoringClient ai,IMonitoringIncidentQueries queries)
    {
        var services=new ServiceCollection(); services.AddSingleton(store); services.AddSingleton(clock); services.AddSingleton(ai); services.AddSingleton(queries);
        services.AddSingleton<ICheckoutEventHistory>(new MonitoringIncidentWriterTests.EventHistory(store));
        services.AddScoped<IMonitoringSnapshotReader,MonitoringSnapshotReader>(); services.AddScoped<MonitoringIncidentWriter>(); return services;
    }
    [Fact]
    public async Task ChangingFallenPersonStatusReconfiguresRunningCamerasOnlyOnTransitions()
    {
        var h = new MonitoringSetupTests.Harness();
        h.AddRule();
        h.Configuration.Status = "ACTIVE";
        var type = new IncidentType { IncidentTypeId = Guid.NewGuid(), Code = "FALLEN_PERSON", Name = "Fallen Person", Status = "INACTIVE" };
        h.Store.Values.Add(type);
        var clock = new Clock();
        var ai = new AiFake();
        using var provider = Services(h.Store, clock, ai, new Queries())
            .AddScoped<FallDetectionSwitch>().AddScoped<FallDetectionSettingsLoader>().BuildServiceProvider();
        var coordinator = new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new MonitoringWorkerOptions()), clock);
        await coordinator.Tick(default);
        Assert.Equal(1, ai.Starts);
        type.Status = "ACTIVE";
        await coordinator.Tick(default);
        await coordinator.Tick(default);
        Assert.Equal(2, ai.Starts);
        type.Status = "INACTIVE";
        await coordinator.Tick(default);
        Assert.Equal(3, ai.Starts);
    }

    [Fact]
    public async Task ChangedSourceReleasesOldOwnerBeforeStartingNewSource()
    {
        var h=new MonitoringSetupTests.Harness(); h.AddRule(); h.Configuration.Status="ACTIVE";
        var clock=new Clock(); var ai=new AiFake { RejectSourceChange=true };
        using var provider=Services(h.Store,clock,ai,new Queries()).BuildServiceProvider();
        var coordinator=new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),Options.Create(new MonitoringWorkerOptions()),clock);
        await coordinator.Tick(default);
        h.Store.Values.OfType<CameraConnection>().Single().StreamUri="http://changed.test/video";
        h.Store.Values.OfType<CameraConnection>().Single().UpdatedAt=clock.UtcNow.AddSeconds(1);
        await coordinator.Tick(default);
        Assert.Equal(1,ai.Stops); Assert.Equal(2,ai.Starts);
        Assert.NotEqual("ERROR",coordinator.Get(h.Camera.CameraId)!.State);
        await coordinator.Shutdown(default);
    }
    private sealed class Clock:IClock { public DateTime UtcNow {get;set;}=new(2026,10,3,0,0,0,DateTimeKind.Utc); }
    [Fact]
    public async Task HighFrameRateMaintainsOperationalEventEpisodeTransitions()
    {
        var h=new MonitoringSetupTests.Harness(); h.AddCongestionRule();
        var r=h.Store.Values.OfType<MonitoringRule>().Single(); r.ParametersJson="{}"; r.SustainSec=0; r.ClearDurationSec=1; r.CooldownSec=2; r.WarningThreshold=1; r.CriticalThreshold=4; h.Configuration.Status="ACTIVE";
        var counted=new CountingStore(h.Store); var clock=new Clock(); var ai=new AiFake();
        using var provider=Services(counted,clock,ai,new Queries()).BuildServiceProvider();
        var coordinator=new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),Options.Create(new MonitoringWorkerOptions()),clock);
        var snap=Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default)); var z=snap.Zones[0];
        AiMeasurementBatch Batch(long seq,long ms,int people)=>new(1,ai.Session,ai.Epoch,seq,clock.UtcNow,ms,snap.Fingerprint,[new(z.ZoneId,z.ConfigId,z.ConfigVersion,people,0)]);
        ai.Batches=[Batch(1,0,3),Batch(2,16,3),Batch(3,33,3)]; await coordinator.Tick(default);
        Assert.Equal(1,counted.Transactions); Assert.Empty(h.Store.Values.OfType<Incident>());
        ai.Batches.Add(Batch(4,50,0)); await coordinator.Tick(default);
        Assert.Equal(1,counted.Transactions); Assert.Null(Assert.Single(h.Store.Values.OfType<OperationalEvent>()).ClearedAt);
        ai.Batches.Add(Batch(5,1050,0)); await coordinator.Tick(default);
        Assert.Null(coordinator.Get(h.Camera.CameraId)!.Zones[0].Rules[0].IncidentId);
        Assert.Equal(2,counted.Transactions); Assert.NotNull(Assert.Single(h.Store.Values.OfType<OperationalEvent>()).ClearedAt);
        ai.Batches.Add(Batch(6,1066,5)); await coordinator.Tick(default);
        Assert.Equal(3,counted.Transactions); Assert.Single(h.Store.Values.OfType<OperationalEvent>());
        var cooling=Assert.Single(coordinator.Get(h.Camera.CameraId)!.Zones[0].Rules);
        Assert.Equal("COOLDOWN",cooling.Reason); Assert.Equal(2m,cooling.CooldownRemainingSec);
        clock.UtcNow=clock.UtcNow.AddSeconds(2);
        ai.Batches.Add(Batch(7,2066,5)); await coordinator.Tick(default);
        Assert.Equal(4,counted.Transactions); Assert.Equal(2,h.Store.Values.OfType<OperationalEvent>().Count());
        Assert.Empty(h.Store.Values.OfType<Incident>()); await coordinator.Shutdown(default);
    }
    [Fact]
    public async Task HazardWriteFailureKeepsOtherRulesRunningAndIsRetried()
    {
        var h=new MonitoringSetupTests.Harness(); h.AddRule(); h.Configuration.Status="ACTIVE";
        var type=new IncidentType { IncidentTypeId=Guid.NewGuid(),Code="PATHWAY_OBSTRUCTION",Name="Pathway Obstruction" };
        var obstruction=new MonitoringRule { RuleId=Guid.NewGuid(),ConfigId=h.Configuration.ConfigId,OutcomeType="INCIDENT",IncidentTypeId=type.IncidentTypeId,SustainSec=5,ClearDurationSec=1,CooldownSec=0 };
        h.Store.Values.AddRange([type,obstruction,new ObstructionObject { ObstructionObjectId=Guid.NewGuid(),Name="Box",Prompt="cardboard box" }]);
        var clock=new Clock(); var ai=new AiFake(); var store=new HazardFailingStore(h.Store);
        var services=Services(store,clock,ai,new Queries());
        services.AddScoped(_=> {
            var notifier=new TaskNotifier(store,clock); var schema=new ReadySchema();
            return new FallenPersonIncidents(store,clock,new IncidentSlaPolicyService(store,clock),new TaskDispatch(store,new StaffRoster(store,new StoreCalendar(StoreCalendar.Zone(null))),
                notifier,new TaskVerification(store,clock,notifier),clock,schema),notifier,schema);
        });
        using var provider=services.BuildServiceProvider();
        var coordinator=new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),Options.Create(new MonitoringWorkerOptions()),clock);
        var snapshot=Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default)); var z=snapshot.Zones[0];
        var episode=Guid.NewGuid();
        AiMeasurementBatch Batch(long seq,int people,string? state)=>new(1,ai.Session,ai.Epoch,seq,clock.UtcNow,seq*1000,snapshot.Fingerprint,[new(z.ZoneId,z.ConfigId,z.ConfigVersion,people,people)],
            Hazards:state is null?null:[new(z.ZoneId,z.ConfigId,z.ConfigVersion,episode,"OBSTRUCTION","cardboard box",state,0,5000,.9,[.1,.1,.5,.5],EndReason:state=="CLEARED"?"RECOVERED":null)]);
        MonitoringRuleRuntimeView View(Guid ruleId)=>Assert.Single(coordinator.Get(h.Camera.CameraId)!.Zones[0].Rules,r=>r.RuleId==ruleId);
        var queueRule=h.Store.Values.OfType<MonitoringRule>().First(r=>r.OutcomeType=="OPERATIONAL_EVENT").RuleId;

        store.Failing=true;
        ai.Batches=[Batch(1,1,"ACTIVE"),Batch(2,2,"ACTIVE")]; await coordinator.Tick(default);
        var runtime=coordinator.Get(h.Camera.CameraId)!;
        Assert.Equal("RUNNING",runtime.State); Assert.Equal(2000,runtime.SourceElapsedMs);
        Assert.Equal(2m,View(queueRule).MetricValue);
        Assert.Equal("CONCURRENT_UPDATE",View(obstruction.RuleId).Reason);
        Assert.Empty(h.Store.Values.OfType<IncidentDetection>());

        store.Failing=false; ai.Batches.Add(Batch(3,2,"ACTIVE")); await coordinator.Tick(default);
        var detection=Assert.Single(h.Store.Values.OfType<IncidentDetection>());

        // The AI reports the end once: a failed write must survive until a later batch without hazards.
        store.Failing=true; ai.Batches.Add(Batch(4,2,"CLEARED")); await coordinator.Tick(default);
        Assert.Null(detection.EndedAt);
        store.Failing=false; ai.Batches.Add(Batch(5,3,null)); await coordinator.Tick(default);
        Assert.NotNull(detection.EndedAt);
        Assert.Equal("OBSERVATION_ENDED",View(obstruction.RuleId).Reason);
        Assert.Equal(3m,View(queueRule).MetricValue);
        await coordinator.Shutdown(default);
    }
    private sealed class ReadySchema:ITaskSchema,IFallDetectionSchema { public Task<bool> Ready(CancellationToken ct)=>Task.FromResult(true); }
    private sealed class HazardFailingStore(ISetupStore inner):ISetupStore {
        public bool Failing;
        private void Guard<T>() { if(Failing && typeof(T)==typeof(IncidentDetection)) throw new Supermarket.Application.ApplicationException("CONCURRENT_UPDATE","Controlled failure",409); }
        public Task<T?> Find<T>(Guid id,CancellationToken ct=default) where T:Entity,new()=>inner.Find<T>(id,ct);
        public Task<List<T>> List<T>(System.Linq.Expressions.Expression<Func<T,bool>>? filter=null,CancellationToken ct=default) where T:Entity,new() { Guard<T>(); return inner.List(filter,ct); }
        public Task Add<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Add(e,ct);
        public Task Update<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Update(e,ct);
        public Task Remove<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Remove(e,ct);
        public Task<T> Transaction<T>(Func<Task<T>> work,CancellationToken ct=default)=>inner.Transaction(work,ct);
    }
    private sealed class CountingStore(ISetupStore inner):ISetupStore {
        public int Transactions;
        public Task<T?> Find<T>(Guid id,CancellationToken ct=default) where T:Entity,new()=>inner.Find<T>(id,ct);
        public Task<List<T>> List<T>(System.Linq.Expressions.Expression<Func<T,bool>>? filter=null,CancellationToken ct=default) where T:Entity,new()=>inner.List(filter,ct);
        public Task Add<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Add(e,ct);
        public Task Update<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Update(e,ct);
        public Task Remove<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Remove(e,ct);
        public Task<T> Transaction<T>(Func<Task<T>> work,CancellationToken ct=default) { Transactions++; return inner.Transaction(work,ct); }
    }
    private sealed class FailingEventStore(ISetupStore inner,Guid eventTypeId):ISetupStore {
        private bool fail=true;
        public Task<T?> Find<T>(Guid id,CancellationToken ct=default) where T:Entity,new()=>inner.Find<T>(id,ct);
        public Task<List<T>> List<T>(System.Linq.Expressions.Expression<Func<T,bool>>? filter=null,CancellationToken ct=default) where T:Entity,new()=>inner.List(filter,ct);
        public Task Add<T>(T e,CancellationToken ct=default) where T:Entity,new() {
            if(fail && e is OperationalEvent operationalEvent && operationalEvent.EventTypeId==eventTypeId) {
                fail=false; throw new Supermarket.Application.ApplicationException("CONCURRENT_UPDATE","Controlled retry",409);
            }
            return inner.Add(e,ct);
        }
        public Task Update<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Update(e,ct);
        public Task Remove<T>(T e,CancellationToken ct=default) where T:Entity,new()=>inner.Remove(e,ct);
        public Task<T> Transaction<T>(Func<Task<T>> work,CancellationToken ct=default)=>inner.Transaction(work,ct);
    }
    [Fact]
    public async Task PartialFrameRetryKeepsSuccessfulRuleAndDoesNotDuplicateEvidence()
    {
        var h=new MonitoringSetupTests.Harness(); h.AddRule(); h.AddCongestionRule();
        var rules=h.Store.Values.OfType<MonitoringRule>().ToArray();
        rules[0].RuleId=Guid.Parse("00000000-0000-0000-0000-000000000001");
        rules[1].RuleId=Guid.Parse("00000000-0000-0000-0000-000000000002");
        foreach(var rule in rules) { rule.SustainSec=1; rule.WarningThreshold=2; rule.CriticalThreshold=4; }
        rules[0].ParametersJson=RuleHysteresis.Merge(null,1,3);
        rules[1].ParametersJson=RuleHysteresis.Merge("{}",1,3);
        h.Configuration.Status="ACTIVE";
        var clock=new Clock(); var ai=new AiFake(); var failing=new FailingEventStore(h.Store,rules[1].EventTypeId!.Value);
        using var provider=Services(failing,clock,ai,new Queries()).BuildServiceProvider();
        var coordinator=new MonitoringCameraCoordinator(provider.GetRequiredService<IServiceScopeFactory>(),Options.Create(new MonitoringWorkerOptions()),clock);
        var snapshot=Assert.Single(await provider.GetRequiredService<IMonitoringSnapshotReader>().ReadAll(default)); var z=snapshot.Zones[0];
        AiMeasurementBatch Batch(long seq,long ms)=>new(1,ai.Session,ai.Epoch,seq,clock.UtcNow,ms,snapshot.Fingerprint,[new(z.ZoneId,z.ConfigId,z.ConfigVersion,3,3)]);
        ai.Batches=[Batch(1,0)]; await coordinator.Tick(default);
        Assert.Empty(h.Store.Values.OfType<OperationalEvent>()); Assert.Equal("RUNNING",coordinator.Get(h.Camera.CameraId)!.State);
        clock.UtcNow=clock.UtcNow.AddSeconds(2); ai.Batches.Add(Batch(2,1000));
        await coordinator.Tick(default);
        Assert.Empty(h.Store.Values.OfType<Incident>()); Assert.Single(h.Store.Values.OfType<OperationalEvent>()); Assert.Equal("ERROR",coordinator.Get(h.Camera.CameraId)!.State);
        clock.UtcNow=clock.UtcNow.AddSeconds(1);
        await coordinator.Tick(default);
        Assert.Empty(h.Store.Values.OfType<Incident>()); Assert.Equal(2,h.Store.Values.OfType<OperationalEvent>().Count());
        await coordinator.Tick(default); Assert.Empty(h.Store.Values.OfType<Incident>()); Assert.Equal(2,h.Store.Values.OfType<OperationalEvent>().Count()); await coordinator.Shutdown(default);
    }
    private sealed class AiFake:IAiMonitoringClient
    {
        public Guid Session=Guid.NewGuid(),Epoch=Guid.NewGuid(); public int Starts,Stops; public bool FailRead; public string State="LIVE"; public List<AiMeasurementBatch> Batches=[];
        public bool RejectSourceChange; private string? priorUri;
        public Task<AiPreviewStatusView> Start(MonitoringCameraSnapshot s,Guid owner,CancellationToken ct) {
            if(RejectSourceChange && priorUri is not null && priorUri!=s.Connection.StreamUri) throw new Supermarket.Application.ApplicationException("AI_SESSION_MONITORING_OWNED","Source changed",409);
            priorUri=s.Connection.StreamUri; Starts++; return Task.FromResult(new AiPreviewStatusView(s.CameraId,State,null,DateTime.UtcNow,0,null,Session,"MONITORING",s.Fingerprint)); }
        public Task<AiMeasurementPage> Read(Guid camera,Guid owner,Guid? session,long after,int limit,CancellationToken ct) {
            if(FailRead) throw new Supermarket.Application.ApplicationException("AI_SERVICE_UNAVAILABLE","Unavailable",503);
            return Task.FromResult(new AiMeasurementPage(1,Session,Batches.FirstOrDefault()?.Sequence??1,Batches.LastOrDefault()?.Sequence??0,false,Batches.Where(b=>b.Sequence>after).Take(limit).ToArray(),State,null));
        }
        public Task Stop(Guid camera,Guid owner,CancellationToken ct) { Stops++; priorUri=null; return Task.CompletedTask; }
    }
    private sealed class Queries:IMonitoringIncidentQueries {
        public bool FailOnce; private int calls;
        public Task EnsureSchema(CancellationToken ct)=>Task.CompletedTask;
        public Task<DateTime?> LatestEndedAt(Guid z,Guid t,CancellationToken ct) {
            if(FailOnce && ++calls==1) { FailOnce=false; throw new Supermarket.Application.ApplicationException("CONCURRENT_UPDATE","Controlled retry",409); }
            return Task.FromResult<DateTime?>(null);
        }
        public Task<IncidentFeedView> PageForCamera(Guid c,IncidentFeedQuery q,CancellationToken ct)=>throw new NotSupportedException();
    }
}
