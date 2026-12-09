using System.Text.Json;
using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError=Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class TaskDetectionEvidenceTests
{
    [Fact]
    public async Task CurrentAssigneeReadsTheExistingEventImageWithoutCopyingIt()
    {
        var w=new World();w.Task.CurrentAssigneeUserId=w.Staff.UserId;
        var file=await w.Reader.ForTask(w.Task.TaskId,"CRITICAL",default);
        Assert.Equal("image/jpeg",file.ContentType);
        Assert.Equal((w.Event.EventId,"private-event-token"),w.Files.Opened);
        w.Task.CurrentAssigneeUserId=Guid.NewGuid();
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForTask(w.Task.TaskId,"CRITICAL",default))).Status);
    }

    [Fact]
    public async Task PendingOfferReadsUntilExpiryAndNeverThroughAnUnassignedTaskUrl()
    {
        var w=new World();
        await w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default);
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForTask(w.Task.TaskId,"CRITICAL",default))).Status);
        w.Clock.UtcNow=w.Offer.ExpiresAt;
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default))).Status);
    }

    [Theory]
    [InlineData("ACCEPTED")]
    [InlineData("EXPIRED")]
    [InlineData("CANCELLED")]
    [InlineData("DECLINED")]
    public async Task ClosedOffersDoNotGrantImageAccess(string status)
    {
        var w=new World();w.Offer.Status=status;
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default))).Status);
        Assert.Null(w.Files.Opened);
    }

    [Fact]
    public async Task AnotherStaffMembersOfferOrTakenTaskDoesNotGrantAccess()
    {
        var w=new World();w.Offer.StaffUserId=Guid.NewGuid();
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default))).Status);
        w.Offer.StaffUserId=w.Staff.UserId;w.Task.CurrentAssigneeUserId=Guid.NewGuid();w.Task.Status=WorkTaskStatus.Accepted;
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default))).Status);
        Assert.Null(w.Files.Opened);
    }

    [Fact]
    public async Task ManualReassignmentCandidateCanReviewWhileTheOfferIsValid()
    {
        var w=new World();w.Task.CurrentAssigneeUserId=Guid.NewGuid();w.Task.Status=WorkTaskStatus.Accepted;w.Offer.DispatchScope=TaskDispatchScope.Manual;
        await w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default);
        w.Task.Status=WorkTaskStatus.InProgress;
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default))).Status);
    }

    [Fact]
    public async Task AcceptedOfferStillWorksForTheCurrentAssignee()
    {
        var w=new World();w.Offer.Status=TaskOfferStatus.Accepted;w.Task.CurrentAssigneeUserId=w.Staff.UserId;w.Task.Status=WorkTaskStatus.InProgress;
        await w.Reader.ForOffer(w.Offer.OfferId,"CRITICAL",default);
    }

    [Theory]
    [InlineData(TaskOrigin.Manual)]
    [InlineData(TaskOrigin.Incident)]
    [InlineData(TaskOrigin.StaffReport)]
    public async Task NonEventTasksNeverReuseAnUnrelatedEventPhoto(string origin)
    {
        var w=new World();w.Task.OriginType=origin;w.Task.CurrentAssigneeUserId=w.Staff.UserId;
        Assert.Equal(404,(await Assert.ThrowsAsync<AppError>(()=>w.Reader.ForTask(w.Task.TaskId,"CRITICAL",default))).Status);
        var view=Assert.Single(await new TaskViews(w.Store).Tasks([w.Task],default));
        Assert.Empty(view.DetectionEvidence);
    }

    [Fact]
    public async Task ViewsCarryOnlyScopedUrlsAndCaptureTimesAndOlderEventsHaveNoImages()
    {
        var w=new World();var views=new TaskViews(w.Store);
        var offer=Assert.Single(await views.Offers([w.Offer],default));
        var task=Assert.Single(await views.Tasks([w.Task],default));
        Assert.Equal($"/api/task-offers/{w.Offer.OfferId}/detection-evidence/CRITICAL",Assert.Single(offer.DetectionEvidence).ImageUrl);
        Assert.Equal($"/api/tasks/{w.Task.TaskId}/detection-evidence/CRITICAL",Assert.Single(task.DetectionEvidence).ImageUrl);
        Assert.DoesNotContain("private-event-token",JsonSerializer.Serialize(new {offer,task}));
        w.Event.MetadataJson=null;
        Assert.Empty(Assert.Single(await views.Tasks([w.Task],default)).DetectionEvidence);
    }

    private sealed class World
    {
        public readonly MonitoringSetupTests.MemoryStore Store=new();
        public readonly MonitoringSetupTests.User Staff=new("STAFF");
        public readonly StaffTaskTests.Clock Clock=new(){UtcNow=new(2026,12,9,10,0,0,DateTimeKind.Utc)};
        public readonly Files Files=new();
        public readonly WorkTask Task;
        public readonly TaskOffer Offer;
        public readonly OperationalEvent Event;
        public readonly TaskDetectionEvidence Reader;
        public World()
        {
            Event=new(){EventId=Guid.NewGuid(),CameraId=Guid.NewGuid()};
            Event.MetadataJson=JsonSerializer.Serialize(new {evidenceFrames=new[]{new EventEvidenceRecord("CRITICAL",Event.CameraId,Guid.NewGuid(),12,Clock.UtcNow,"private-event-token")}},new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Task=new(){TaskId=Guid.NewGuid(),OriginType=TaskOrigin.OperationalEvent,EventId=Event.EventId,Status=WorkTaskStatus.Offered};
            Offer=new(){OfferId=Guid.NewGuid(),TaskId=Task.TaskId,StaffUserId=Staff.UserId,Status=TaskOfferStatus.Pending,ExpiresAt=Clock.UtcNow.AddMinutes(1),DispatchScope="SAME_ZONE"};
            Store.Values.AddRange([Event,Task,Offer]);
            Reader=new(Store,Staff,Clock,Files);
        }
    }
    private sealed class Files:ITaskEvidenceStorage
    {
        public (Guid,string)? Opened;
        public Task<StoredEvidence> Save(Guid id,Stream content,string name,string type,long length,CancellationToken ct)=>throw new InvalidOperationException("Detection images must not be copied.");
        public Task<EvidenceFile?> Open(Guid id,string token,CancellationToken ct){Opened=(id,token);return Task.FromResult<EvidenceFile?>(new(Stream.Null,"image/jpeg"));}
        public Task Delete(Guid id,string token,CancellationToken ct)=>throw new InvalidOperationException("Viewing must not delete evidence.");
    }
}
