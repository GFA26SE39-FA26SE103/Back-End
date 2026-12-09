using Microsoft.Extensions.DependencyInjection;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure.Monitoring;
using Xunit;

namespace Supermarket.Tests;

public sealed class OperationalEventEvidenceTests
{
    private static readonly DateTime Now=new(2026,12,9,9,0,0,DateTimeKind.Utc);

    [Fact]
    public async Task EvidenceIsBoundedIdempotentAndDoesNotExposeStorageTokens()
    {
        var store=new MonitoringSetupTests.MemoryStore();
        var row=new OperationalEvent { EventId=Guid.NewGuid(),CameraId=Guid.NewGuid(),MetadataJson="{\"metric\":7}" };
        store.Values.Add(row);
        var files=new Files();
        var evidence=new OperationalEventEvidence(store,new MonitoringSetupTests.User("OPERATOR"),files);
        var frame=new EventEvidenceRecord("WARNING",row.CameraId,Guid.NewGuid(),10,Now,"private-token");
        Assert.True(await evidence.Attach(row.EventId,frame,default));
        Assert.False(await evidence.Attach(row.EventId,frame with {Token="duplicate"},default));
        Assert.False(await evidence.Attach(row.EventId,frame with {CameraId=Guid.NewGuid()},default));
        Assert.True(await evidence.Attach(row.EventId,frame with {Priority="CRITICAL",Sequence=20},default));
        Assert.Equal(2,OperationalEventEvidence.Views(row.MetadataJson).Length);
        var visible=System.Text.Json.JsonSerializer.Serialize(OperationalEventEvidence.Views(row.MetadataJson));
        Assert.DoesNotContain("private-token",visible);
        var preserved=OperationalEventEvidence.Preserve(row.MetadataJson,"{\"metric\":8}");
        Assert.Contains("\"metric\":8",preserved); Assert.Equal(2,OperationalEventEvidence.Read(preserved).Length);
        await evidence.Open(row.EventId,"WARNING",default);
        Assert.Equal((row.EventId,"private-token"),files.Opened);
    }

    [Theory]
    [InlineData("STAFF")]
    [InlineData("")]
    public async Task EvidenceCannotBypassEventReadAuthorization(string role)
    {
        var evidence=new OperationalEventEvidence(new MonitoringSetupTests.MemoryStore(),new MonitoringSetupTests.User(role),new Files());
        var error=await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(()=>evidence.Open(Guid.NewGuid(),"WARNING",default));
        Assert.Equal(403,error.Status);
    }

    [Fact]
    public async Task MissingOrMalformedEvidenceDoesNotBreakOlderEvents()
    {
        Assert.Empty(OperationalEventEvidence.Read("invalid"));
        Assert.Empty(OperationalEventEvidence.Read("{\"evidenceFrames\":42}"));
        var store=new MonitoringSetupTests.MemoryStore();var row=new OperationalEvent { EventId=Guid.NewGuid() };store.Values.Add(row);
        var evidence=new OperationalEventEvidence(store,new MonitoringSetupTests.User("MANAGER"),new Files());
        var error=await Assert.ThrowsAsync<Supermarket.Application.ApplicationException>(()=>evidence.Open(row.EventId,"WARNING",default));
        Assert.Equal(404,error.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureUsesTheMeasuredFrameAndFailuresDoNotUndoTheEvent(bool fail)
    {
        var store=new MonitoringSetupTests.MemoryStore();var row=new OperationalEvent { EventId=Guid.NewGuid(),CameraId=Guid.NewGuid() };store.Values.Add(row);
        var ai=new Ai { Fail=fail }; var files=new Files();
        using var services=new ServiceCollection().AddSingleton<ISetupStore>(store)
            .AddSingleton<ICurrentUser>(new MonitoringSetupTests.User("OPERATOR"))
            .AddSingleton<ITaskEvidenceStorage>(files).AddSingleton<IAiMonitoringClient>(ai)
            .AddTransient<OperationalEventEvidence>().BuildServiceProvider();
        var batch=new AiMeasurementBatch(1,Guid.NewGuid(),Guid.NewGuid(),71,Now,7000,"f",[]);
        var result=new IncidentWriteResult(true,false,false,null,"THRESHOLD_SUSTAINED",OperationalEventId:row.EventId,EvidencePriority:"WARNING");
        await EventEvidenceCapture.Save(services,result,row.CameraId,Guid.NewGuid(),batch,default);
        Assert.Equal((batch.SessionId,batch.Sequence),ai.Requested);
        Assert.Single(store.Values.OfType<OperationalEvent>());
        Assert.Equal(fail?0:1,OperationalEventEvidence.Read(row.MetadataJson).Length);
        if(!fail)
        {
            await EventEvidenceCapture.Save(services,result,row.CameraId,Guid.NewGuid(),batch,default);
            Assert.Equal(1,files.Deleted);
        }
    }

    [Fact]
    public async Task StorageFailureLeavesTheCommittedEventAvailable()
    {
        var store=new MonitoringSetupTests.MemoryStore();var row=new OperationalEvent {EventId=Guid.NewGuid(),CameraId=Guid.NewGuid()};store.Values.Add(row);
        var files=new Files {Fail=true};
        using var services=new ServiceCollection().AddSingleton<ISetupStore>(store)
            .AddSingleton<ICurrentUser>(new MonitoringSetupTests.User("OPERATOR"))
            .AddSingleton<ITaskEvidenceStorage>(files).AddSingleton<IAiMonitoringClient>(new Ai())
            .AddTransient<OperationalEventEvidence>().BuildServiceProvider();
        await EventEvidenceCapture.Save(services,new(true,false,false,null,"RAISED",OperationalEventId:row.EventId,EvidencePriority:"CRITICAL"),
            row.CameraId,Guid.NewGuid(),new(1,Guid.NewGuid(),Guid.NewGuid(),3,Now,1000,"f",[]),default);
        Assert.Single(store.Values.OfType<OperationalEvent>());Assert.Empty(OperationalEventEvidence.Read(row.MetadataJson));
    }

    private sealed class Ai:IAiMonitoringClient
    {
        public bool Fail; public (Guid,long) Requested;
        public Task<byte[]?> EventEvidence(Guid camera,Guid owner,Guid session,long sequence,CancellationToken ct)
        { Requested=(session,sequence); if(Fail)throw new HttpRequestException();return Task.FromResult<byte[]?>([255,216,255,217]); }
        public Task<AiPreviewStatusView> Start(MonitoringCameraSnapshot s,Guid owner,CancellationToken ct)=>throw new NotSupportedException();
        public Task<AiMeasurementPage> Read(Guid camera,Guid owner,Guid? session,long sequence,int limit,CancellationToken ct)=>throw new NotSupportedException();
        public Task Stop(Guid camera,Guid owner,CancellationToken ct)=>Task.CompletedTask;
    }
    private sealed class Files:ITaskEvidenceStorage
    {
        public (Guid,string) Opened;public int Deleted;public bool Fail;
        public Task<StoredEvidence> Save(Guid id,Stream content,string name,string type,long length,CancellationToken ct)
        {if(Fail)throw new IOException("Storage unavailable");return Task.FromResult(new StoredEvidence("private-token",type));}
        public Task<EvidenceFile?> Open(Guid id,string token,CancellationToken ct){Opened=(id,token);return Task.FromResult<EvidenceFile?>(new(Stream.Null,"image/jpeg"));}
        public Task Delete(Guid id,string token,CancellationToken ct){Deleted++;return Task.CompletedTask;}
    }
}
