using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
namespace Supermarket.Tests;
[Collection("SqlApi")]
[Trait("Category", "SqlIntegration")]
public sealed class MonitoringRuntimeApiFlowTests
{
    [Fact]
    public async Task SilentSourceExpiresItsCountAndRecoversOnlyOnANewMeasurement()
    {
        await using var h = new MonitoringRuntimeTestSupport();
        await h.Initialize();
        var (camera, zone, draft) = await h.Configure(recorded: false);
        await h.Activate(zone.ZoneId, draft);
        await h.Worker.Tick(default);
        h.Ai.Add(0, 2);
        var initialTime = h.Ai.Batches.Single().CapturedAt;
        h.Clock.UtcNow = initialTime;
        await h.Worker.Tick(default);
        var path = $"/api/cameras/{camera.CameraId}/monitoring-runtime";
        async Task<MonitoringCameraRuntimeView> Read() =>
            await MonitoringRuntimeTestSupport.Read<MonitoringCameraRuntimeView>(await h.Client.GetAsync(path));
        var initial = await Read();
        Assert.False(initial.IsStale);
        Assert.Equal(2, Assert.Single(initial.Zones).PeopleCount);
        h.Clock.UtcNow = initialTime.AddMinutes(1);
        await h.Worker.Tick(default); // The transport is up but returns no new frames.
        var stalled = await Read();
        Assert.True(stalled.IsStale);
        Assert.Equal(initial.ObservedAt, stalled.ObservedAt);
        Assert.Null(Assert.Single(stalled.Zones).PeopleCount);
        h.Ai.Add(1000, 5);
        h.Ai.Batches[^1] = h.Ai.Batches[^1] with { CapturedAt = initialTime.AddSeconds(1) };
        await h.Worker.Tick(default);
        Assert.Equal(initial.ObservedAt, (await Read()).ObservedAt);
        Assert.Empty(await h.Rows<OperationalEvent>());
        h.Ai.Add(60000, 1);
        h.Ai.Batches[^1] = h.Ai.Batches[^1] with { CapturedAt = h.Clock.UtcNow };
        await h.Worker.Tick(default);
        var recovered = await Read();
        Assert.False(recovered.IsStale);
        Assert.Equal(h.Clock.UtcNow, recovered.ObservedAt);
        Assert.Equal(1, Assert.Single(recovered.Zones).PeopleCount);
    }

    [Fact]
    public async Task MovingCameraCoverageKeepsTheOriginalZoneOnHistoricalEvents()
    {
        await using var h = new MonitoringRuntimeTestSupport();
        await h.Initialize();
        var (camera, oldZone, draft) = await h.Configure(clearDurationSec: 1);
        var active = await h.Activate(oldZone.ZoneId, draft);
        await h.Worker.Tick(default);
        h.Ai.Add(0, 2);
        h.Ai.Add(1000, 2);
        h.Ai.Add(2000, 0);
        h.Ai.Add(3000, 0);
        await h.Worker.Tick(default);
        var original = Assert.Single(await h.Rows<OperationalEvent>());
        Assert.NotNull(original.ClearedAt);
        var currentConfig = await MonitoringRuntimeTestSupport.Read<MonitoringConfigurationView>(
            await h.Client.GetAsync($"/api/zones/{oldZone.ZoneId}/monitoring"));
        await h.Activate(oldZone.ZoneId, currentConfig, false);
        await h.Worker.Tick(default);
        var mappings = $"/api/cameras/{camera.CameraId}/zones";
        (await h.Client.DeleteAsync($"{mappings}/{oldZone.ZoneId}")).EnsureSuccessStatusCode();
        var next = await MonitoringRuntimeTestSupport.Read<ZoneView>(await h.Client.PostAsJsonAsync(
            $"/api/floors/{camera.FloorId}/zones", new ZoneRequest(Guid.NewGuid().ToString("N"), "New aisle", "AISLES", MonitoringRuntimeTestSupport.Roi) { AreaM2 = 1 }));
        (await h.Client.PutAsJsonAsync($"{mappings}/{next.ZoneId}", new MappingRequest(MonitoringRuntimeTestSupport.Roi))).EnsureSuccessStatusCode();
        var rule = new MonitoringRuleRequest(active.Rules.Single().EventTypeId, 2, 4, "PEOPLE_PER_M2", 1, 30, WarningExitThreshold: 1, CriticalExitThreshold: 3);
        var nextDraft = await MonitoringRuntimeTestSupport.Read<MonitoringConfigurationView>(await h.Client.PutAsJsonAsync(
            $"/api/zones/{next.ZoneId}/monitoring", new MonitoringRequest("New aisle", Rules: [rule])));
        await h.Activate(next.ZoneId, nextDraft);
        await h.Worker.Tick(default);
        h.Ai.Add(0, 2);
        h.Ai.Add(1000, 2);
        await h.Worker.Tick(default);
        var events = await h.Rows<OperationalEvent>();
        var historical = Assert.Single(events, e => e.EventId == original.EventId);
        Assert.Equal((oldZone.ZoneId, camera.CameraId, original.DetectedAt, original.ClearedAt),
            (historical.ZoneId, historical.CameraId, historical.DetectedAt, historical.ClearedAt));
        var latest = Assert.Single(events, e => e.EventId != original.EventId);
        Assert.Equal((next.ZoneId, camera.CameraId), (latest.ZoneId, latest.CameraId));
    }

    [Fact]
    public async Task TwoZoneVersionsReconfigureWithoutStopOrRecordedRewind()
    {
        await using var h=new MonitoringRuntimeTestSupport(); await h.Initialize();
        var (camera,zone,first)=await h.Configure();
        var secondZone=await MonitoringRuntimeTestSupport.Read<ZoneView>(await h.Client.PostAsJsonAsync($"/api/floors/{camera.FloorId}/zones",new ZoneRequest(Guid.NewGuid().ToString("N"),"Second ROI","QUEUE",MonitoringRuntimeTestSupport.Roi) { AreaM2=1 }));
        await MonitoringRuntimeTestSupport.Read<MappingView>(await h.Client.PutAsJsonAsync($"/api/cameras/{camera.CameraId}/zones/{secondZone.ZoneId}",new MappingRequest(MonitoringRuntimeTestSupport.Roi)));
        var congestion=(await h.Client.GetFromJsonAsync<MonitoringEventTypeView[]>("/api/operational-event-types/monitoring"))!.Single(t=>t.Code=="CONGESTION");
        var second=await MonitoringRuntimeTestSupport.Read<MonitoringConfigurationView>(await h.Client.PutAsJsonAsync($"/api/zones/{secondZone.ZoneId}/monitoring",new MonitoringRequest("Second zone",.8m,[new(congestion.EventTypeId,2,4,"PEOPLE_PER_M2",1,30,WarningExitThreshold:1,CriticalExitThreshold:3)])));
        first=await h.Activate(zone.ZoneId,first); await h.Worker.Tick(default); h.Ai.Add(0,3); await h.Worker.Tick(default);
        var session=h.Worker.Get(camera.CameraId)!.SessionId;
        second=await h.Activate(secondZone.ZoneId,second); await h.Worker.Tick(default);
        Assert.Equal(0,h.Ai.Stops); Assert.Equal(2,h.Ai.Starts); Assert.Equal(session,h.Worker.Get(camera.CameraId)!.SessionId);
        h.Ai.Add(1000,3,secondZone.ZoneId,0);
        h.Ai.Add(2000,3,secondZone.ZoneId,2);
        h.Ai.Add(3000,3,secondZone.ZoneId,2);
        await h.Worker.Tick(default);
        Assert.Equal(2,(await h.Rows<OperationalEvent>()).Length);
        var runtime=h.Worker.Get(camera.CameraId)!; Assert.Equal(3000,runtime.SourceElapsedMs); Assert.Equal(2,runtime.Zones.Length);
        Assert.Equal(first.UpdatedAt,runtime.Zones.Single(z=>z.ZoneId==zone.ZoneId).ConfigVersion);
        Assert.Equal(second.UpdatedAt,runtime.Zones.Single(z=>z.ZoneId==secondZone.ZoneId).ConfigVersion);
    }
    [Fact]
    public async Task DraftToOperationalEventEscalationEofViewerIndependenceAndRestart()
    {
        await using var h=new MonitoringRuntimeTestSupport(); await h.Initialize();
        var (camera,zone,draft)=await h.Configure(clearDurationSec:1); var active=await h.Activate(zone.ZoneId,draft);
        await h.Worker.Tick(default); h.Ai.Add(0,2); h.Ai.Add(1000,2); await h.Worker.Tick(default);
        var operationalEvent=Assert.Single(await h.Rows<OperationalEvent>()); Assert.Equal("WARNING",operationalEvent.Priority); Assert.Equal("ACTIVE",operationalEvent.Status);
        var url=$"/api/cameras/{camera.CameraId}";
        var attached=await MonitoringRuntimeTestSupport.Read<AiPreviewStatusView>(await h.Client.PostAsync(url+"/ai-preview/start",null)); Assert.Equal("MONITORING",attached.Purpose);
        await MonitoringRuntimeTestSupport.Read<AiPreviewStatusView>(await h.Client.PostAsJsonAsync(url+"/ai-preview/stop",new { viewerLeaseId=attached.ViewerLeaseId })); Assert.Equal(1,h.Ai.ViewerStarts); Assert.Equal(1,h.Ai.ViewerStops); Assert.Equal(0,h.Ai.Stops);
        h.Ai.Add(2000,4); h.Ai.Add(3000,4); await h.Worker.Tick(default);
        operationalEvent=Assert.Single(await h.Rows<OperationalEvent>()); Assert.Equal("CRITICAL",operationalEvent.Priority);
        h.Ai.Add(4000,0); h.Ai.Add(5000,0); h.Ai.State="COMPLETED"; await h.Worker.Tick(default); await h.Worker.Tick(default);
        Assert.Single(await h.Rows<OperationalEvent>()); Assert.Equal(1,h.Ai.Starts);
        var clearedAt = Assert.IsType<DateTime>(Assert.Single(await h.Rows<OperationalEvent>()).ClearedAt);
        var feed=await MonitoringRuntimeTestSupport.Read<IncidentFeedView>(await h.Client.GetAsync(url+"/incidents")); Assert.Empty(feed.Items);
        var runtime=await MonitoringRuntimeTestSupport.Read<MonitoringCameraRuntimeView>(await h.Client.GetAsync(url+"/monitoring-runtime")); Assert.Equal("COMPLETED",runtime.State); Assert.Equal(0,Assert.Single(runtime.Zones).PeopleCount);
        await h.Worker.Shutdown(default); h.Ai.State="LIVE";
        await h.Worker.Tick(default); h.Ai.Add(0,3); h.Ai.Add(1000,3); await h.Worker.Tick(default);
        Assert.Single(await h.Rows<OperationalEvent>()); // A restart does not clear the persisted cooldown.
        h.Clock.UtcNow = clearedAt.AddSeconds(active.Rules.Single().CooldownSec + 1);
        h.Ai.Add(2000,3); h.Ai.Add(3000,3); await h.Worker.Tick(default);
        Assert.Equal(2,(await h.Rows<OperationalEvent>()).Length);
        active=await MonitoringRuntimeTestSupport.Read<MonitoringConfigurationView>(await h.Client.GetAsync($"/api/zones/{zone.ZoneId}/monitoring"));
        active=await h.Activate(zone.ZoneId,active,false);
        var stopping=await MonitoringRuntimeTestSupport.Read<MonitoringCameraRuntimeView>(await h.Client.GetAsync(url+"/monitoring-runtime"));
        Assert.Equal("STOPPING",stopping.State); Assert.Equal("MONITORING_STOP_PENDING",stopping.Reason);
        active=await MonitoringRuntimeTestSupport.Read<MonitoringConfigurationView>(await h.Client.GetAsync($"/api/zones/{zone.ZoneId}/monitoring"));
        var tooEarly=await h.Client.PostAsJsonAsync($"/api/zones/{zone.ZoneId}/monitoring/activate",new MonitoringActivationRequest(active.UpdatedAt));
        Assert.Equal(System.Net.HttpStatusCode.Conflict,tooEarly.StatusCode);
        using(var problem=System.Text.Json.JsonDocument.Parse(await tooEarly.Content.ReadAsStringAsync()))
            Assert.Equal("MONITORING_STOP_PENDING",problem.RootElement.GetProperty("code").GetString());
        await h.Worker.Tick(default); Assert.False(h.Worker.IsMonitoringOwned(camera.CameraId));
        Assert.Equal("NO_ACTIVE_CONFIGURATION",(await MonitoringRuntimeTestSupport.Read<MonitoringCameraRuntimeView>(await h.Client.GetAsync(url+"/monitoring-runtime"))).Reason);
        var previousSession=attached.SessionId;
        await h.Activate(zone.ZoneId,active); await h.Worker.Tick(default);
        Assert.NotEqual(previousSession,h.Worker.Get(camera.CameraId)!.SessionId);
        h.Ai.Add(0,1); await h.Worker.Tick(default); Assert.Equal(0,h.Worker.Get(camera.CameraId)!.SourceElapsedMs);
    }

    [Fact]
    public async Task QueuedOldVersionCannotWriteAfterDeactivateAndSqlFeedPagesTiedHistory()
    {
        await using var h=new MonitoringRuntimeTestSupport(); await h.Initialize();
        var (camera,zone,draft)=await h.Configure(); var active=await h.Activate(zone.ZoneId,draft); await h.Worker.Tick(default);
        h.Ai.Add(0,3); await h.Worker.Tick(default); h.Ai.Add(1000,3);
        h.Ai.BeforeRead=()=>h.Execute("UPDATE dbo.MonitoringConfiguration SET status='INACTIVE',updated_at=DATEADD(ms,1,updated_at) WHERE config_id=@id",("@id",active.ConfigId)).GetAwaiter().GetResult();
        await h.Worker.Tick(default); Assert.Empty(await h.Rows<Incident>()); Assert.Empty(await h.Rows<OperationalEvent>());
        await h.Execute("""
          DECLARE @type uniqueidentifier = (SELECT incident_type_id FROM dbo.IncidentType WHERE code='CLEANLINESS_ISSUE');
          DECLARE @reporter uniqueidentifier = (SELECT TOP(1) user_id FROM dbo.UserAccount ORDER BY user_id);
          SELECT TOP(1000) NEWID() AS incident_id, NEWID() AS report_id INTO #history
          FROM sys.all_objects a CROSS JOIN sys.all_objects b;
          INSERT dbo.StaffReport(report_id,reported_by_user_id,zone_id,title,status,confirmed_at,created_at,updated_at,incident_type_id,report_category)
          SELECT report_id,@reporter,@zone,'History','CONFIRMED',@time,@time,@time,@type,'POTENTIAL_INCIDENT' FROM #history;
          INSERT dbo.Incident(incident_id,incident_type_id,zone_id,staff_report_id,source_type,title,status,closed_at,created_at,updated_at)
          SELECT incident_id,@type,@zone,report_id,'STAFF_REPORT','History','CLOSED',@time,@time,@time FROM #history;
          DROP TABLE #history;
          """,("@zone",zone.ZoneId),("@time",h.Clock.UtcNow));
        var root=$"/api/cameras/{camera.CameraId}/incidents";
        Assert.Empty((await MonitoringRuntimeTestSupport.Read<IncidentFeedView>(await h.Client.GetAsync(root))).Items);
        var seen=new HashSet<Guid>(); string path=root+"?includeEnded=true&limit=100";
        while(true) {
            var page=await MonitoringRuntimeTestSupport.Read<IncidentFeedView>(await h.Client.GetAsync(path)); Assert.InRange(page.Items.Length,1,100);
            foreach(var row in page.Items) Assert.True(seen.Add(row.IncidentId));
            if(!page.HasMore) break;
            path=root+$"?includeEnded=true&limit=100&afterCreatedAt={Uri.EscapeDataString(page.NextCreatedAt!.Value.ToString("O"))}&afterIncidentId={page.NextIncidentId}";
        }
        Assert.Equal(1000,seen.Count);
    }

    [Fact]
    public async Task ConcurrentSerializableWritersRetryToOneOpenIncidentAndIdempotentEvidence()
    {
        await using var h=new MonitoringRuntimeTestSupport(); await h.Initialize();
        var (_,zone,draft)=await h.Configure(); await h.Activate(zone.ZoneId,draft); await h.Worker.Tick(default);
        var snapshot=h.Ai.Snapshot; var z=snapshot.Zones[0]; var r=z.Rules[0];
        IncidentObservationCommand Command() {
            var batch=new AiMeasurementBatch(1,Guid.NewGuid(),Guid.NewGuid(),1,h.Clock.UtcNow,1000,snapshot.Fingerprint,[new(z.ZoneId,z.ConfigId,z.ConfigVersion,3,0)]);
            return new(snapshot,z,r,batch,batch.Zones[0],new(new(),"WARNING",1000,0,"THRESHOLD_SUSTAINED"),true);
        }
        var commands=new[] {Command(),Command()};
        async Task Write(IncidentObservationCommand cmd) {
            for(var attempt=0;;attempt++) {
                using var scope=h.Factory.Services.CreateScope();
                try { await scope.ServiceProvider.GetRequiredService<MonitoringIncidentWriter>().Apply(cmd,default); return; }
                catch(Supermarket.Application.ApplicationException e) when(attempt<3 && e.Code is "CONCURRENT_UPDATE" or "DATABASE_CONFLICT") { await Task.Delay(20); }
            }
        }
        await Task.WhenAll(commands.Select(Write)); await Write(commands[0]);
        Assert.Empty(await h.Rows<Incident>()); Assert.Single(await h.Rows<OperationalEvent>());
    }
}
