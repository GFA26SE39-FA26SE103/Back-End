using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Ai;
using Xunit;
namespace Supermarket.Tests;
public sealed class AiMonitoringClientTests
{
    [Fact]
    public async Task SendsIncidentRulesAsHazardConfigInTheExistingMonitoringSession()
    {
        var version = DateTime.UtcNow; var cameraId = Guid.NewGuid(); var zoneId = Guid.NewGuid();
        var handler = new Handler(async request => {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var hazards = json.RootElement.GetProperty("hazard_detection");
            var zone = hazards.GetProperty("zone_settings")[0];
            Assert.Equal(zoneId, zone.GetProperty("zone_id").GetGuid());
            // Required by the AI contract: without prompts it rejects the whole camera session.
            Assert.Equal(["cardboard box", "ladder"], hazards.GetProperty("obstruction").GetProperty("prompts").EnumerateArray().Select(p => p.GetString()));
            Assert.Equal(15, zone.GetProperty("obstruction").GetProperty("sustain_seconds").GetInt32());
            Assert.Equal(.4, zone.GetProperty("obstruction").GetProperty("min_block_ratio").GetDouble());
            return Json(new { camera_id=cameraId, state="STARTING", session_id=Guid.NewGuid(), purpose="MONITORING", updated_at=version, frame_sequence=0 });
        });
        var client = new AiMonitoringClient(new HttpClient(handler) { BaseAddress=new("http://ai.test") }, Options.Create(new AiPreviewOptions()), new Protector());
        await client.Start(new(cameraId, new CameraConnection { SourceType="LIVE", Protocol="HTTP", StreamUri="http://camera.test/video" }, "f",
            [new(zoneId,"Aisle",Guid.NewGuid(),version,[new(0,0),new(1,0),new(0,1)],.5m,
                [new(Guid.NewGuid(),Guid.NewGuid(),"PATHWAY_OBSTRUCTION","Obstruction","OBSTRUCTION","",0,0,15,0,ClearDurationSec:10,
                    OutcomeType:"INCIDENT",ParametersJson:"{\"minBlockRatio\":0.4}",ObstructionPrompts:["cardboard box","ladder"])])]), Guid.NewGuid(), default);
    }
    [Fact]
    public async Task StartsPrivateSnapshotAndReadsOrderedSourceTimeWithoutLeakingCredentials()
    {
        var camera=Guid.NewGuid(); var owner=Guid.NewGuid(); var session=Guid.NewGuid(); var zone=Guid.NewGuid(); var config=Guid.NewGuid(); var version=DateTime.Parse("2026-10-03T00:00:00Z").ToUniversalTime();
        var handler=new Handler(async r=> {
            Assert.Equal("key",r.Headers.GetValues("X-AI-Service-Key").Single());
            if(r.Method==HttpMethod.Post) {
                Assert.Equal($"/monitoring/sessions/{camera}/start",r.RequestUri!.AbsolutePath);
                using var body=JsonDocument.Parse(await r.Content!.ReadAsStringAsync());
                Assert.Equal(owner.ToString(),body.RootElement.GetProperty("owner_id").GetString());
                Assert.Equal("http://camera.test/video",body.RootElement.GetProperty("stream_url").GetString());
                Assert.Equal("password",body.RootElement.GetProperty("password").GetString());
                Assert.Equal(.8m,body.RootElement.GetProperty("zones")[0].GetProperty("confidence").GetDecimal());
                Assert.Equal(1,body.RootElement.GetProperty("protocol_version").GetInt32());
                return Json(new { camera_id=camera,state="STARTING",session_id=session,purpose="MONITORING",updated_at=version,frame_sequence=0 });
            }
            Assert.Equal(owner.ToString(),r.Headers.GetValues("X-AI-Monitoring-Owner").Single());
            Assert.Contains("limit=64",r.RequestUri!.Query);
            return Json(new { protocol_version=1,session_id=session,oldest_sequence=1,newest_sequence=1,gap=false,state="LIVE",batches=new[] {new { protocol_version=1,session_id=session,continuity_id=Guid.NewGuid(),sequence=1,captured_at=version,source_elapsed_ms=5000,configuration_fingerprint="f",zones=new[] {new { zone_id=zone,config_id=config,config_version=version,people_count=3,queue_count=1 }} }} });
        });
        var client=new AiMonitoringClient(new HttpClient(handler){BaseAddress=new("http://ai.test")},Options.Create(new AiPreviewOptions { InternalServiceKey="key" }),new Protector());
        var snapshot=new MonitoringCameraSnapshot(camera,new CameraConnection { CameraId=camera,SourceType="LIVE",Protocol="HTTP",StreamUri="http://camera.test/video",Username="viewer",CredentialSecretRef="encrypted" },"f",
            [new MonitoringZoneSnapshot(zone,"Queue",config,version,[new(0,0),new(1,0),new(0,1)],.8m,[new(Guid.NewGuid(),Guid.NewGuid(),"LONG_QUEUE","Queue","QUEUE_LENGTH","PEOPLE",1,2,1,300)])]);
        var started=await client.Start(snapshot,owner,default);
        Assert.Equal("MONITORING",started.Purpose);
        Assert.DoesNotContain("password",JsonSerializer.Serialize(started));
        var page=await client.Read(camera,owner,null,0,64,default);
        Assert.Equal(5000,Assert.Single(page.Batches).SourceElapsedMs);
        Assert.Equal(1,page.Batches[0].Zones[0].QueueCount);
    }
    [Fact]
    public async Task RejectsInvalidCountAndUnknownProtocolWithSanitizedError()
    {
        var handler=new Handler(_=>Task.FromResult(Json(new { protocol_version=3,session_id=Guid.NewGuid(),oldest_sequence=1,newest_sequence=0,gap=false,state="LIVE",batches=Array.Empty<object>() })));
        var client=new AiMonitoringClient(new HttpClient(handler){BaseAddress=new("http://ai.test")},Options.Create(new AiPreviewOptions()),new Protector());
        var error=await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(()=>client.Read(Guid.NewGuid(),Guid.NewGuid(),null,0,64,default));
        Assert.Equal("AI_MEASUREMENT_INVALID",error.Code);
    }
    private sealed class Protector:ICredentialProtector { public string Protect(string s)=>"encrypted"; public string Unprotect(string s)=>"password"; }
    [Theory]
    [InlineData(-1,0)]
    [InlineData(1,2)]
    public async Task RejectsInvalidAggregateCounts(int people,int queue)
    {
        var session=Guid.NewGuid(); var utc=DateTime.UtcNow;
        var handler=new Handler(_=>Task.FromResult(Json(new { protocol_version=1,session_id=session,oldest_sequence=1,newest_sequence=1,gap=false,state="LIVE",batches=new[] {new { protocol_version=1,session_id=session,continuity_id=Guid.NewGuid(),sequence=1,captured_at=utc,source_elapsed_ms=0,configuration_fingerprint="f",zones=new[] {new {zone_id=Guid.NewGuid(),config_id=Guid.NewGuid(),config_version=utc,people_count=people,queue_count=queue}}}}})));
        var client=new AiMonitoringClient(new HttpClient(handler){BaseAddress=new("http://ai.test")},Options.Create(new AiPreviewOptions()),new Protector());
        Assert.Equal("AI_MEASUREMENT_INVALID",(await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(()=>client.Read(Guid.NewGuid(),Guid.NewGuid(),null,0,64,default))).Code);
    }
    [Fact]
    public async Task RejectsContradictoryBufferRangeEvenWithNoBatches()
    {
        var handler=new Handler(_=>Task.FromResult(Json(new {protocol_version=1,session_id=Guid.NewGuid(),oldest_sequence=5,newest_sequence=1,gap=true,state="COMPLETED",batches=Array.Empty<object>()})));
        var client=new AiMonitoringClient(new HttpClient(handler){BaseAddress=new("http://ai.test")},Options.Create(new AiPreviewOptions()),new Protector());
        Assert.Equal("AI_MEASUREMENT_INVALID",(await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(()=>client.Read(Guid.NewGuid(),Guid.NewGuid(),null,0,64,default))).Code);
    }
    [Fact]
    public async Task SendsFallCriteriaOnlyWhileTheSwitchIsOnAndValidatesFallObservations()
    {
        var camera=Guid.NewGuid(); var session=Guid.NewGuid(); var zone=Guid.NewGuid(); var config=Guid.NewGuid(); var utc=DateTime.Parse("2026-12-03T00:00:00Z").ToUniversalTime();
        JsonElement? started=null; object fall=new { zone_id=zone,config_id=config,config_version=utc,episode_id=Guid.NewGuid(),track_id=3,state="FALLEN",
            started_elapsed_ms=1000,confidence=.8,method="POSE",bbox=new[] {.1,.2,.3,.4} };
        var handler=new Handler(async r=> {
            if(r.Method==HttpMethod.Post) { started=JsonDocument.Parse(await r.Content!.ReadAsStringAsync()).RootElement.Clone();
                return Json(new { camera_id=camera,state="STARTING",session_id=session,purpose="MONITORING",updated_at=utc,frame_sequence=0 }); }
            return Json(new { protocol_version=1,session_id=session,oldest_sequence=1,newest_sequence=1,gap=false,state="LIVE",batches=new[] {new { protocol_version=1,session_id=session,
                continuity_id=Guid.NewGuid(),sequence=1,captured_at=utc,source_elapsed_ms=5000,configuration_fingerprint="f",
                zones=new[] {new { zone_id=zone,config_id=config,config_version=utc,people_count=1,queue_count=0 }},falls=new[] {fall} }} });
        });
        var snapshot=new MonitoringCameraSnapshot(camera,new CameraConnection { CameraId=camera,SourceType="LIVE",Protocol="HTTP",StreamUri="http://camera.test/video" },"f",
            [new MonitoringZoneSnapshot(zone,"Aisle",config,utc,[new(0,0),new(1,0),new(0,1)],.5m,[])]);
        var http=new HttpClient(handler){BaseAddress=new("http://ai.test")};
        var fallSwitch=new FallDetectionSwitch();
        var enabled=new AiMonitoringClient(http,Options.Create(new AiPreviewOptions()),new Protector(),
            fallSwitch);
        await enabled.Start(snapshot,Guid.NewGuid(),default);
        Assert.False(started!.Value.TryGetProperty("fall_detection",out _));
        fallSwitch.Use(true, new FallDetectionParameters(4,12,60));
        await enabled.Start(snapshot,Guid.NewGuid(),default);
        var criteria=started!.Value.GetProperty("fall_detection");
        Assert.Equal((4d,12d,.6),(criteria.GetProperty("sustain_seconds").GetDouble(),criteria.GetProperty("clear_seconds").GetDouble(),criteria.GetProperty("min_confidence").GetDouble()));
        fallSwitch.Use(true, new FallDetectionParameters(2,8,40)); // saved from the web
        await enabled.Start(snapshot,Guid.NewGuid(),default);
        criteria=started!.Value.GetProperty("fall_detection");
        Assert.Equal((2d,8d,.4),(criteria.GetProperty("sustain_seconds").GetDouble(),criteria.GetProperty("clear_seconds").GetDouble(),criteria.GetProperty("min_confidence").GetDouble()));
        var observed=Assert.Single(Assert.Single((await enabled.Read(camera,Guid.NewGuid(),null,0,64,default)).Batches).Falls!);
        Assert.Equal(("FALLEN",3,"POSE"),(observed.State,observed.TrackId,observed.Method));
        fall=new { zone_id=zone,config_id=config,config_version=utc,episode_id=Guid.NewGuid(),track_id=3,state="LYING",
            started_elapsed_ms=1000,confidence=.8,method="POSE",bbox=new[] {.1,.2,.3,.4} };
        Assert.Equal("AI_MEASUREMENT_INVALID",(await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(()=>enabled.Read(camera,Guid.NewGuid(),null,0,64,default))).Code);
    }
    [Fact]
    public async Task EventEvidenceBindsOwnerSessionAndSequenceAndRejectsInvalidMedia()
    {
        var camera=Guid.NewGuid();var owner=Guid.NewGuid();var session=Guid.NewGuid();
        var valid=true;
        using var http=new HttpClient(new Handler(request=>
        {
            Assert.Equal($"/monitoring/sessions/{camera}/events/evidence?session_id={session}&sequence=42",request.RequestUri!.PathAndQuery);
            Assert.Equal(owner.ToString(),Assert.Single(request.Headers.GetValues("X-AI-Monitoring-Owner")));
            Assert.Equal("test-key",Assert.Single(request.Headers.GetValues("X-AI-Service-Key")));
            var content=new ByteArrayContent(valid?[255,216,255,217]:[1,2,3,4]);
            content.Headers.ContentType=new("image/jpeg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=content});
        })){BaseAddress=new("http://ai.test")};
        var client=new AiMonitoringClient(http,Options.Create(new AiPreviewOptions { InternalServiceKey="test-key" }),new Protector());
        Assert.NotNull(await client.EventEvidence(camera,owner,session,42,default));
        valid=false;
        Assert.Null(await client.EventEvidence(camera,owner,session,42,default));
    }

    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> respond):HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken c)=>respond(r); }
    private static HttpResponseMessage Json(object body)=>new(HttpStatusCode.OK) { Content=new StringContent(JsonSerializer.Serialize(body),Encoding.UTF8,"application/json") };
}
