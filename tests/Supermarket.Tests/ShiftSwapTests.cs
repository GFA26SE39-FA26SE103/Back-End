using Supermarket.Application;
using Supermarket.Domain;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;
namespace Supermarket.Tests;

public sealed class ShiftSwapTests
{
    // Monday 19/10/2026 10:00 store time (UTC+7). Morning 06-10, Evening 14-18 local.
    private static readonly DateTime Now = new(2026, 10, 19, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Fri = new(2026, 10, 23), Sat = new(2026, 10, 24);

    [Fact]
    public async Task ManagerPagesFilterBeforePagingAndReachPastTheLegacyLimit()
    {
        var w = new World();
        var staff = w.Staff("An"); var shift = w.Assign(staff, w.Morning, Fri);
        var manager = w.Swaps(w.User("MANAGER", "Lan"));
        for (var i = 0; i < 202; i++)
            w.Store.Values.Add(new ShiftSwapRequest {
                SwapRequestId = Guid.NewGuid(), RequestedByUserId = staff, RequestType = SwapType.Cover,
                RequesterShiftAssignmentId = shift.ShiftAssignmentId, CreatedAt = Now,
                Status = i == 0 ? SwapStatus.Rejected : SwapStatus.Approved
            });
        var first = await manager.ForManager(SwapStatus.Approved, default);
        Assert.Equal(200, first.Length);
        var last = await manager.ManagerPage(SwapStatus.Approved, 21, 10, default);
        Assert.Equal((201, 21, 10), (last.Total, last.Page, last.PageSize));
        Assert.DoesNotContain(Assert.Single(last.Items).SwapRequestId, first.Select(item => item.SwapRequestId));
        var other = await manager.ManagerPage(SwapStatus.Rejected, 10, 10, default);
        Assert.Equal((1, 1), (other.Total, other.Page));
        Assert.Equal(SwapStatus.Rejected, Assert.Single(other.Items).Status);
    }

    [Fact]
    public async Task CoverCandidatesHideColleaguesWhoOverlapAreUnavailableOrOverTheWeeklyLimit()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); w.Assign(binh, w.Morning, Sat);
        var chi = w.Staff("Chi"); w.Assign(chi, w.Evening, Fri);
        var dung = w.Staff("Dung"); w.Unavailable(dung, Fri, 12, 23);
        var em = w.Staff("Em"); foreach (var day in Enumerable.Range(19, 6)) { w.Assign(em, w.Morning, new DateOnly(2026, 10, day)); w.Assign(em, w.Evening, new DateOnly(2026, 10, day)); }

        var result = await w.Swaps(an).Candidates(mine.ShiftAssignmentId, SwapType.Cover, default);

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(binh, candidate.Colleague.UserId);
        Assert.Null(candidate.Shift);
        Assert.Equal(8, candidate.WeeklyHoursAfter);
        Assert.True(candidate.Recommended);
        Assert.Equal(4, result.HiddenCount);
        Assert.Equal(w.Local(Fri, 14).AddHours(-24), result.Deadline);
        _ = chi; _ = em;
    }

    [Fact]
    public async Task SwapCandidatesListTheColleaguesShiftsThatCanBeExchanged()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var sat = w.Assign(binh, w.Morning, Sat);
        var chi = w.Staff("Chi"); w.Assign(chi, w.Evening, Fri);

        var result = await w.Swaps(an).Candidates(mine.ShiftAssignmentId, SwapType.Swap, default);

        // Chi's Friday evening is the same shift, so there is nothing to exchange with Chi.
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal((binh, sat.ShiftAssignmentId), (candidate.Colleague.UserId, candidate.Shift!.ShiftAssignmentId));
        Assert.Equal(2, result.HiddenCount);
    }

    [Fact]
    public async Task SwapRequestGoesToTheColleagueAndExpires24HoursBeforeTheEarliestShift()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var theirs = w.Assign(binh, w.Morning, Sat);

        var view = await w.Swaps(an).Create(new(mine.ShiftAssignmentId, SwapType.Swap, binh, theirs.ShiftAssignmentId, SwapReason.Study, " Exam "), default);

        Assert.Equal((SwapStatus.PendingPeer, "REQUESTER", "Exam"), (view.Status, view.ViewerRole, view.Note));
        Assert.Equal(w.Local(Fri, 14) - TimeSpan.FromHours(24), view.ExpiresAt);
        Assert.True(view.CanCancel); Assert.False(view.CanRespond);
        Assert.Empty(view.Checks);
        Assert.Equal(new[] { binh }, w.Recipients(ShiftSwaps.Received));
        var received = Assert.Single(await w.Swaps(binh).Mine("received", default));
        Assert.True(received.CanRespond); Assert.Equal("TARGET", received.ViewerRole);
        Assert.Empty(await w.Swaps(binh).Mine("sent", default));
    }

    [Fact]
    public async Task AcceptedSwapNeedsManagerApprovalAndThenExchangesBothShifts()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var theirs = w.Assign(binh, w.Morning, Sat);
        var manager = w.User("MANAGER", "Lan");
        var id = (await w.Swaps(an).Create(new(mine.ShiftAssignmentId, SwapType.Swap, binh, theirs.ShiftAssignmentId, null, null), default)).SwapRequestId;

        var accepted = await w.Swaps(binh).Respond(id, new(true), default);
        Assert.Equal(SwapStatus.PendingManager, accepted.Status);
        Assert.Equal(Now, accepted.TargetRespondedAt);
        Assert.Equal((an, binh), (mine.UserId, theirs.UserId));
        Assert.Equal(new[] { an }, w.Recipients(ShiftSwaps.PeerAccepted));
        Assert.Equal(new[] { manager }, w.Recipients(ShiftSwaps.PendingApproval));
        var queued = Assert.Single(await w.Swaps(manager).ForManager(null, default));
        Assert.True(queued.CanDecide);

        var approved = await w.Swaps(manager).Approve(id, new("OK"), default);

        Assert.Equal((SwapStatus.Approved, manager, "OK"), (approved.Status, approved.DecidedBy!.UserId, approved.DecisionNote));
        Assert.Equal((binh, an), (mine.UserId, theirs.UserId));
        Assert.Equal(new[] { an, binh }.Order(), w.Recipients(ShiftSwaps.Approved).Order());
        Assert.Empty(await w.Swaps(manager).ForManager(null, default));
        var replay = await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).Approve(id, new("Repeated"), default));
        Assert.Equal("SWAP_NOT_PENDING", replay.Code);
        Assert.Equal((binh, an), (mine.UserId, theirs.UserId));
    }

    [Fact]
    public async Task ApprovedCoverMovesTheRequestersShiftToTheColleague()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var id = (await w.Swaps(an).Create(new(mine.ShiftAssignmentId, SwapType.Cover, binh, null, SwapReason.Health, null), default)).SwapRequestId;
        var pending = await w.Swaps(an).Get(id, default);
        Assert.Equal(SwapStatus.PendingManager, pending.Status);
        Assert.Null(pending.Target);
        Assert.Contains("Suggested colleague: Binh", pending.Note);
        Assert.Empty(await w.Swaps(binh).Mine("received", default));

        await w.Swaps(manager).AssignCover(id, new(binh, "Approved replacement"), default);

        Assert.Equal(binh, mine.UserId);
        Assert.Equal(SwapStatus.Approved, (await w.Swaps(an).Get(id, default)).Status);
        Assert.Empty(await w.Swaps(an).Mine("received", default));
    }

    [Fact]
    public async Task StaffCanAskManagerForHelpAndManagerAssignsCoverWithoutPeerAcceptance()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");

        var help = await w.Swaps(an).RequestManagerHelp(new(mine.ShiftAssignmentId, SwapReason.Health, "Need help"), default);

        Assert.Equal(SwapStatus.PendingManager, help.Status);
        Assert.Null(help.Target);
        Assert.Equal(new[] { manager }, w.Recipients(ShiftSwaps.ManagerHelp));
        Assert.Equal(help.SwapRequestId, Assert.Single(await w.Swaps(manager).ForManager(null, default)).SwapRequestId);
        var candidate = Assert.Single((await w.Swaps(manager).ManagerCandidates(help.SwapRequestId, default)).Candidates);
        Assert.Equal(binh, candidate.Colleague.UserId);

        var assigned = await w.Swaps(manager).AssignCover(help.SwapRequestId, new(binh, "Manager coverage decision"), default);

        Assert.Equal(SwapStatus.Approved, assigned.Status);
        Assert.Equal(binh, mine.UserId);
        Assert.Equal(manager, assigned.DecidedBy!.UserId);
        Assert.Equal(new[] { an, binh }.Order(), w.Recipients(ShiftSwaps.Approved).Order());
    }

    [Fact]
    public async Task ManagerCanDirectlyCoverOrSwapBeforeThe24HourDeadline()
    {
        var w = new World();
        var manager = w.User("MANAGER", "Lan");
        var an = w.Staff("An"); var urgent = w.Assign(an, w.Morning, Fri);
        var binh = w.Staff("Binh");

        var covered = await w.Swaps(manager).Direct(new(SwapType.Cover, urgent.ShiftAssignmentId, binh, null, "Urgent absence"), default);
        Assert.Equal((SwapStatus.Approved, binh), (covered.Status, urgent.UserId));

        var chi = w.Staff("Chi"); var first = w.Assign(chi, w.Evening, Fri);
        var dung = w.Staff("Dung"); var second = w.Assign(dung, w.Morning, Sat);
        var swapped = await w.Swaps(manager).Direct(new(SwapType.Swap, first.ShiftAssignmentId, dung, second.ShiftAssignmentId, "Balance coverage"), default);

        Assert.Equal(SwapStatus.Approved, swapped.Status);
        Assert.Equal((dung, chi), (first.UserId, second.UserId));
        Assert.Equal("Balance coverage", swapped.DecisionNote);
    }

    [Fact]
    public async Task ApprovalRechecksTheRulesAndLeavesTheScheduleUnchangedWhenOneFails()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var theirs = w.Assign(binh, w.Morning, Sat);
        var manager = w.User("MANAGER", "Lan");
        var id = (await w.Swaps(an).Create(new(mine.ShiftAssignmentId, SwapType.Swap, binh, theirs.ShiftAssignmentId, null, null), default)).SwapRequestId;
        await w.Swaps(binh).Respond(id, new(true), default);
        w.Unavailable(an, Sat, 5, 12);

        var detail = await w.Swaps(manager).Get(id, default);
        Assert.Contains(detail.Checks, c => c.Code == "AVAILABLE" && !c.Passed);
        var error = await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).Approve(id, new(null), default));

        Assert.Equal("SWAP_NOT_ALLOWED", error.Code);
        Assert.Contains("An is not marked unavailable", error.Message);
        Assert.Equal((an, binh), (mine.UserId, theirs.UserId));
        Assert.Equal(SwapStatus.PendingManager, (await w.Swaps(manager).Get(id, default)).Status);
    }

    [Fact]
    public async Task RequestsAfterTheDeadlineOrForAShiftWithAnOpenRequestAreRefused()
    {
        var w = new World();
        var an = w.Staff("An"); var tomorrow = w.Assign(an, w.Morning, new(2026, 10, 20)); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var chi = w.Staff("Chi");

        var late = await Assert.ThrowsAsync<AppError>(() => w.Exchange(an, tomorrow, binh, null, null));
        Assert.Equal("SWAP_NOT_ALLOWED", late.Code); Assert.Contains("24 hours before", late.Message);

        await w.Exchange(an, mine, binh, null, null);
        var twice = await Assert.ThrowsAsync<AppError>(() => w.Exchange(an, mine, chi, null, null));
        Assert.Contains("only one pending", twice.Message);
    }

    [Fact]
    public async Task RequesterCancelsWhilePendingAndColleagueCanOnlyWithdrawAfterAccepting()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri); var other = w.Assign(an, w.Morning, Sat);
        var binh = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var first = (await w.Exchange(an, mine, binh, null, null)).SwapRequestId;

        var notYet = await Assert.ThrowsAsync<AppError>(() => w.Swaps(binh).Cancel(first, new(null), default));
        Assert.Equal("SWAP_NOT_PENDING", notYet.Code);
        var cancelled = await w.Swaps(an).Cancel(first, new("Plans changed"), default);
        Assert.Equal((SwapStatus.Cancelled, an, "Plans changed"), (cancelled.Status, cancelled.CancelledBy!.UserId, cancelled.CancellationReason));
        Assert.Equal(new[] { binh }, w.Recipients(ShiftSwaps.Cancelled));

        var second = (await w.Exchange(an, other, binh, null, null)).SwapRequestId;
        await w.Swaps(binh).Respond(second, new(true), default);
        var withdrawn = await w.Swaps(binh).Cancel(second, new(null), default);
        Assert.Equal((SwapStatus.Cancelled, binh), (withdrawn.Status, withdrawn.CancelledBy!.UserId));
        Assert.Contains(manager, w.Recipients(ShiftSwaps.Cancelled));
        Assert.Equal(an, other.UserId);
    }

    [Fact]
    public async Task DeclinedRequestEndsWithoutReachingTheManager()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var id = (await w.Exchange(an, mine, binh, null, null)).SwapRequestId;

        var declined = await w.Swaps(binh).Respond(id, new(false), default);

        Assert.Equal(SwapStatus.DeclinedByPeer, declined.Status);
        Assert.Equal(new[] { an }, w.Recipients(ShiftSwaps.PeerDeclined));
        Assert.Empty(await w.Swaps(manager).ForManager(null, default));
        Assert.Equal("SWAP_NOT_PENDING", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(binh).Respond(id, new(true), default))).Code);
    }

    [Fact]
    public async Task PendingRequestsExpireAtTheDeadlineAndCanNoLongerChange()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var id = (await w.Exchange(an, mine, binh, null, null)).SwapRequestId;
        await w.Swaps(binh).Respond(id, new(true), default);

        w.Clock.UtcNow = w.Local(Fri, 14) - TimeSpan.FromHours(24);
        Assert.Equal(SwapStatus.Expired, (await w.Swaps(manager).Get(id, default)).Status);
        Assert.Equal("SWAP_EXPIRED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).Approve(id, new(null), default))).Code);
        Assert.Equal(1, await w.Swaps(manager).ExpireDue(default));
        Assert.Equal(0, await w.Swaps(manager).ExpireDue(default));

        var expired = await w.Swaps(an).Get(id, default);
        Assert.Equal(SwapStatus.Expired, expired.Status);
        Assert.False(expired.CanCancel);
        Assert.Equal(new[] { an, binh, manager }.Order(), w.Recipients(ShiftSwaps.Expired).Order());
        Assert.Equal(an, mine.UserId);
    }

    [Fact]
    public async Task RolesAndRequiredFieldsAreEnforced()
    {
        var w = new World();
        var an = w.Staff("An"); var mine = w.Assign(an, w.Evening, Fri);
        var binh = w.Staff("Binh"); var chi = w.Staff("Chi"); var manager = w.User("MANAGER", "Lan"); var op = w.User("OPERATOR", "Op");
        var id = (await w.Exchange(an, mine, binh, null, null)).SwapRequestId;
        await w.Swaps(binh).Respond(id, new(true), default);

        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => w.Swaps(an).Approve(id, new(null), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<AppError>(() => w.Exchange(manager, mine, binh, null, null))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<AppError>(() => w.Swaps(chi).Get(id, default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<AppError>(() => w.Swaps(op).Get(id, default))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<AppError>(() => w.Swaps(chi).Respond(id, new(true), default))).Status);
        Assert.Equal("INVALID_FIELD", (await Assert.ThrowsAsync<DomainException>(() => w.Swaps(manager).Reject(id, new(" "), default))).Code);
        Assert.Equal("TARGET_SHIFT_REQUIRED", (await Assert.ThrowsAsync<DomainException>(() => w.Swaps(an).Create(new(mine.ShiftAssignmentId, SwapType.Swap, binh, null, null, null), default))).Code);
        Assert.Equal("INVALID_REASON", (await Assert.ThrowsAsync<DomainException>(() => w.Exchange(an, mine, binh, "BORED", null))).Code);

        var rejected = await w.Swaps(manager).Reject(id, new("Zone B is short that evening"), default);
        Assert.Equal((SwapStatus.Rejected, "Zone B is short that evening"), (rejected.Status, rejected.DecisionNote));
        Assert.Equal(an, mine.UserId);
    }

    [Theory]
    [InlineData("SWAP", false)]
    [InlineData("COVER", false)]
    [InlineData("SWAP", true)]
    [InlineData("COVER", true)]
    public async Task SpecialtyMismatchOrMissingSpecialtyHidesCandidatesAndRejectsRequests(string type, bool missing)
    {
        var w = new World();
        var a = w.Staff("An"); var mine = w.Assign(a, w.Evening, Fri);
        var b = w.Staff("Binh"); var theirs = w.Assign(b, w.Morning, Sat);
        w.SetSpecialty(b, missing ? null : Guid.NewGuid());
        var candidates = await w.Swaps(a).Candidates(mine.ShiftAssignmentId, type, default);
        Assert.Empty(candidates.Candidates);
        Assert.Equal(2, candidates.HiddenCount);
        var error = await Assert.ThrowsAsync<AppError>(() => w.Swaps(a).Create(
            new(mine.ShiftAssignmentId, type, b, type == SwapType.Swap ? theirs.ShiftAssignmentId : null, null, null), default));
        Assert.Equal("SWAP_NOT_ALLOWED", error.Code);
        Assert.Contains("same assigned specialty", error.Message);
        Assert.Empty(w.Store.Values.OfType<ShiftSwapRequest>());
        Assert.Equal((a, b), (mine.UserId, theirs.UserId));
    }

    [Theory]
    [InlineData("SWAP", false)]
    [InlineData("COVER", false)]
    [InlineData("SWAP", true)]
    [InlineData("COVER", true)]
    public async Task SpecialtyChangeIsRecheckedAtPeerAcceptanceAndManagerApproval(string type, bool changeBeforeApproval)
    {
        var w = new World();
        var a = w.Staff("An"); var mine = w.Assign(a, w.Evening, Fri);
        var b = w.Staff("Binh"); var theirs = w.Assign(b, w.Morning, Sat);
        var manager = w.User("MANAGER", "Lan");
        var id = (await w.Swaps(a).Create(new(mine.ShiftAssignmentId, type, b,
            type == SwapType.Swap ? theirs.ShiftAssignmentId : null, null, null), default)).SwapRequestId;
        if (type == SwapType.Swap && changeBeforeApproval) await w.Swaps(b).Respond(id, new(true), default);
        // Account edits after the request must invalidate both peer and Manager decisions.
        w.SetSpecialty(a, null);
        var error = await Assert.ThrowsAsync<AppError>(() => type == SwapType.Cover
            ? w.Swaps(manager).AssignCover(id, new(b, "Replacement"), default)
            : changeBeforeApproval ? w.Swaps(manager).Approve(id, new(null), default) : w.Swaps(b).Respond(id, new(true), default));
        Assert.Equal("SWAP_NOT_ALLOWED", error.Code);
        Assert.Equal((a, b), (mine.UserId, theirs.UserId));
        var detail = await w.Swaps(manager).Get(id, default);
        Assert.Equal(type == SwapType.Cover || changeBeforeApproval ? SwapStatus.PendingManager : SwapStatus.PendingPeer, detail.Status);
        if (type == SwapType.Swap) Assert.Contains(detail.Checks, c => c.Code == "SPECIALTY_COMPATIBLE" && !c.Passed);
        else Assert.Empty((await w.Swaps(manager).ManagerCandidates(id, default)).Candidates);
        Assert.Empty(w.Recipients(ShiftSwaps.Approved));
    }

    [Fact]
    public async Task ManagerAssistedCoverFiltersAndRechecksSpecialtyBeforeChangingTheSchedule()
    {
        var w = new World();
        var a = w.Staff("An"); var mine = w.Assign(a, w.Evening, Fri);
        var b = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var id = (await w.Swaps(a).RequestManagerHelp(new(mine.ShiftAssignmentId, null, null), default)).SwapRequestId;
        Assert.Single((await w.Swaps(manager).ManagerCandidates(id, default)).Candidates);
        w.SetSpecialty(b, Guid.NewGuid());
        Assert.Empty((await w.Swaps(manager).ManagerCandidates(id, default)).Candidates);
        Assert.Equal("SWAP_NOT_ALLOWED", (await Assert.ThrowsAsync<AppError>(() =>
            w.Swaps(manager).AssignCover(id, new(b, "Cover absence"), default))).Code);
        Assert.Equal(a, mine.UserId);
        var request = Assert.Single(w.Store.Values.OfType<ShiftSwapRequest>());
        Assert.Null(request.TargetUserId);
        Assert.Equal(SwapStatus.PendingManager, request.Status);
    }

    [Theory]
    [InlineData("SWAP")]
    [InlineData("COVER")]
    public async Task ManagerDirectCannotBypassSpecialtyOrCancelAnExistingRequestOnFailure(string type)
    {
        var w = new World();
        var a = w.Staff("An"); var mine = w.Assign(a, w.Evening, Fri);
        var b = w.Staff("Binh"); var theirs = w.Assign(b, w.Morning, Sat);
        var manager = w.User("MANAGER", "Lan");
        var pending = await w.Swaps(a).RequestManagerHelp(new(mine.ShiftAssignmentId, null, null), default);
        w.SetSpecialty(b, Guid.NewGuid());
        var error = await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).Direct(
            new(type, mine.ShiftAssignmentId, b, type == SwapType.Swap ? theirs.ShiftAssignmentId : null, "Urgent cover"), default));
        Assert.Equal("SWAP_NOT_ALLOWED", error.Code);
        Assert.Equal((a, b), (mine.UserId, theirs.UserId));
        Assert.Equal(pending.SwapRequestId, Assert.Single(w.Store.Values.OfType<ShiftSwapRequest>()).SwapRequestId);
        Assert.Equal(SwapStatus.PendingManager, (await w.Swaps(manager).Get(pending.SwapRequestId, default)).Status);
    }

    [Fact]
    public async Task TwoStaffWithoutSpecialtiesAreNotCompatible()
    {
        var w = new World(); var a = w.Staff("An"); var b = w.Staff("Binh");
        var mine = w.Assign(a, w.Evening, Fri);
        w.SetSpecialty(a, null); w.SetSpecialty(b, null);
        Assert.Empty((await w.Swaps(a).Candidates(mine.ShiftAssignmentId, SwapType.Cover, default)).Candidates);
        Assert.Equal("SWAP_NOT_ALLOWED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(a).Create(
            new(mine.ShiftAssignmentId, SwapType.Cover, b, null, null, null), default))).Code);
    }

    [Fact]
    public async Task SuggestedCoverRemainsAdvisoryAndManagerCanChooseSomeoneElseBeforeTheDeadline()
    {
        var w = new World(); var a = w.Staff("An"); var b = w.Staff("Binh"); var c = w.Staff("Chi"); var manager = w.User("MANAGER", "Lan");
        var mine = w.Assign(a, w.Morning, Fri);
        var help = await w.Swaps(a).RequestManagerHelp(new(mine.ShiftAssignmentId, SwapReason.Health, "Unable to attend", b), default);
        Assert.Equal(SwapStatus.PendingManager, help.Status);
        Assert.Equal(w.Local(mine.WorkDate, 6).AddHours(-24), help.ExpiresAt);
        Assert.Null(help.Target);
        Assert.Contains("Suggested colleague: Binh", help.Note);
        Assert.Empty(await w.Swaps(b).Mine("received", default));
        Assert.Equal("COVER_ASSIGNMENT_REQUIRED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).Approve(help.SwapRequestId, new(null), default))).Code);
        await w.Swaps(manager).AssignCover(help.SwapRequestId, new(c, "Alternative replacement"), default);
        Assert.Equal(c, mine.UserId);
        Assert.Contains(c, w.Recipients(ShiftSwaps.Approved));
        Assert.DoesNotContain(b, w.Recipients(ShiftSwaps.Approved));
    }

    [Fact]
    public async Task CoverRechecksDailyLimitAndAllowsOnePublishedStaffInZone()
    {
        var w = new World(); var a = w.Staff("An"); var b = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var mine = w.Assign(a, w.Evening, Fri);
        var help = await w.Swaps(a).RequestManagerHelp(new(mine.ShiftAssignmentId, null, null), default);
        w.Assign(b, w.Morning, Fri);
        var midday = new Shift { ShiftId = Guid.NewGuid(), WeekStart = new(2026, 10, 19), Name = "Midday", StartTime = new(10, 0), EndTime = new(14, 0) };
        w.Store.Values.Add(midday); w.Assign(b, midday, Fri);
        Assert.Empty((await w.Swaps(manager).ManagerCandidates(help.SwapRequestId, default)).Candidates);
        var hours = await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).AssignCover(help.SwapRequestId, new(b, "Cover"), default));
        Assert.Contains("12/8", hours.Message);
        Assert.Equal(a, mine.UserId);
        var reserve = w.Store.Values.OfType<ShiftAssignment>().Single(x => x.ShiftId == w.Evening.ShiftId && x.WorkDate == Fri && x.UserId != a);
        reserve.Status = ShiftAssignmentStatus.Cancelled;
        var other = w.Staff("Dung");
        var approved = await w.Swaps(manager).AssignCover(help.SwapRequestId, new(other, "Cover"), default);
        Assert.Equal(SwapStatus.Approved, approved.Status);
        Assert.Equal(other, mine.UserId);
        Assert.Equal(other, (await w.Swaps(a).Get(help.SwapRequestId, default)).Target!.UserId);
    }

    [Theory]
    [InlineData("CREATE", -1, true)]
    [InlineData("CREATE", 0, false)]
    [InlineData("CREATE", 1, false)]
    [InlineData("PEER", -1, true)]
    [InlineData("PEER", 0, false)]
    [InlineData("PEER", 1, false)]
    [InlineData("MANAGER", -1, true)]
    [InlineData("MANAGER", 0, false)]
    [InlineData("MANAGER", 1, false)]
    public async Task EveryStaffSwapDecisionUsesTheEarlierShiftCutoff(string stage, int secondsFromCutoff, bool allowed)
    {
        var w = new World(); var a = w.Staff("An"); var b = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var mine = w.Assign(a, w.Evening, Fri); var theirs = w.Assign(b, w.Morning, Sat);
        Guid? requestId = null;
        if (stage != "CREATE")
        {
            requestId = (await w.Swaps(a).Create(new(mine.ShiftAssignmentId, SwapType.Swap, b, theirs.ShiftAssignmentId, null, null), default)).SwapRequestId;
            if (stage == "MANAGER") await w.Swaps(b).Respond(requestId.Value, new(true), default);
        }
        w.Clock.UtcNow = w.Local(Fri, 14).AddHours(-24).AddSeconds(secondsFromCutoff);
        async Task Decide()
        {
            if (stage == "CREATE")
                requestId = (await w.Swaps(a).Create(new(mine.ShiftAssignmentId, SwapType.Swap, b, theirs.ShiftAssignmentId, null, null), default)).SwapRequestId;
            else if (stage == "PEER") await w.Swaps(b).Respond(requestId!.Value, new(true), default);
            else await w.Swaps(manager).Approve(requestId!.Value, new("Approved"), default);
        }
        if (allowed)
        {
            await Decide();
            var request = w.Store.Values.OfType<ShiftSwapRequest>().Single(r => r.SwapRequestId == requestId);
            Assert.Equal(stage == "CREATE" ? SwapStatus.PendingPeer : stage == "PEER" ? SwapStatus.PendingManager : SwapStatus.Approved, request.Status);
            Assert.Equal(stage == "MANAGER" ? (b, a) : (a, b), (mine.UserId, theirs.UserId));
        }
        else
        {
            Assert.Equal(stage == "CREATE" ? "SWAP_NOT_ALLOWED" : "SWAP_EXPIRED",
                (await Assert.ThrowsAsync<AppError>(Decide)).Code);
            Assert.Equal((a, b), (mine.UserId, theirs.UserId));
            if (stage == "CREATE") Assert.Empty(w.Store.Values.OfType<ShiftSwapRequest>());
        }
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public async Task CoverWithOrWithoutSuggestionAndDirectChangesUseThe24HourCutoff(int secondsFromCutoff, bool allowed)
    {
        var w = new World(); var a = w.Staff("An"); var b = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var mine = w.Assign(a, w.Morning, Fri);
        w.Clock.UtcNow = w.Local(Fri, 6).AddHours(-24).AddSeconds(secondsFromCutoff);
        if (allowed)
        {
            var help = await w.Swaps(a).RequestManagerHelp(new(mine.ShiftAssignmentId, null, null, b), default);
            Assert.Equal(w.Local(Fri, 6).AddHours(-24), help.ExpiresAt);
            Assert.Equal(help.ExpiresAt, (await w.Swaps(manager).ManagerCandidates(help.SwapRequestId, default)).Deadline);
            await w.Swaps(manager).AssignCover(help.SwapRequestId, new(b, "Replacement"), default);
            Assert.Equal(b, mine.UserId);
        }
        else
        {
            foreach (var suggestion in new Guid?[] { null, b })
                Assert.Equal("SWAP_NOT_ALLOWED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(a).RequestManagerHelp(new(mine.ShiftAssignmentId, null, null, suggestion), default))).Code);
            Assert.Equal("SWAP_NOT_ALLOWED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(a).Candidates(mine.ShiftAssignmentId, SwapType.Cover, default))).Code);
            Assert.Equal("SWAP_NOT_ALLOWED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).Direct(new(SwapType.Cover, mine.ShiftAssignmentId, b, null, "Cover"), default))).Code);
            Assert.Equal(a, mine.UserId);
            Assert.Empty(w.Store.Values.OfType<ShiftSwapRequest>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingCoverExpiresAtTheCutoffIncludingLegacyStoredDeadlines(bool legacy)
    {
        var w = new World(); var a = w.Staff("An"); var b = w.Staff("Binh"); var manager = w.User("MANAGER", "Lan");
        var mine = w.Assign(a, w.Morning, Fri);
        var help = await w.Swaps(a).RequestManagerHelp(new(mine.ShiftAssignmentId, null, null), default);
        if (legacy) w.Store.Values.OfType<ShiftSwapRequest>().Single().ExpiresAt = w.Local(Fri, 6);
        w.Clock.UtcNow = w.Local(Fri, 6).AddHours(-24);
        var view = await w.Swaps(manager).Get(help.SwapRequestId, default);
        Assert.Equal(SwapStatus.Expired, view.Status); Assert.False(view.CanDecide); Assert.False(view.CanCancel);
        Assert.Equal(w.Clock.UtcNow, view.ExpiresAt);
        Assert.Equal("SWAP_EXPIRED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).AssignCover(help.SwapRequestId, new(b, "Replacement"), default))).Code);
        Assert.Equal("SWAP_EXPIRED", (await Assert.ThrowsAsync<AppError>(() => w.Swaps(manager).ManagerCandidates(help.SwapRequestId, default))).Code);
        Assert.Equal(a, mine.UserId);
        Assert.Equal(1, await w.Swaps(manager).ExpireDue(default));
        Assert.Equal(0, await w.Swaps(manager).ExpireDue(default));
        Assert.Equal(SwapStatus.Expired, w.Store.Values.OfType<ShiftSwapRequest>().Single().Status);
    }

    private sealed class World
    {
        public MonitoringSetupTests.MemoryStore Store { get; } = new();
        public StaffTaskTests.Clock Clock { get; } = new() { UtcNow = Now };
        public StoreCalendar Calendar { get; } = new(StoreCalendar.Zone(null));
        public Shift Morning { get; } = new() { ShiftId = Guid.NewGuid(), WeekStart = new(2026, 10, 19), Name = "Morning", StartTime = new(6, 0), EndTime = new(10, 0) };
        public Shift Evening { get; } = new() { ShiftId = Guid.NewGuid(), WeekStart = new(2026, 10, 19), Name = "Evening", StartTime = new(14, 0), EndTime = new(18, 0) };
        private readonly Zone zone = new() { ZoneId = Guid.NewGuid(), Code = "B", Name = "Zone B · Checkout", MinStaff = 1 };
        private readonly SwapPlanner planner;
        private readonly TaskNotifier notifier;
        private readonly Guid specialtyId = Guid.NewGuid();
        private readonly Guid reserveId;

        public World()
        {
            foreach (var role in new[] { "ADMIN", "OPERATOR", "MANAGER", "STAFF" }) Store.Values.Add(new Role { RoleId = Guid.NewGuid(), Name = role });
            Store.Values.AddRange([Morning, Evening, zone, new StaffSpecialty { SpecialtyId = specialtyId, Code = "SPC-01", Name = "Checkout" }]);
            reserveId = Staff("Coverage reserve");
            SetSpecialty(reserveId, Guid.NewGuid());
            planner = new SwapPlanner(Store, Calendar);
            notifier = new TaskNotifier(Store, Clock);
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
            SetSpecialty(id, specialtyId);
            return id;
        }
        public void SetSpecialty(Guid userId, Guid? specialty)
            => Store.Values.OfType<UserAccount>().Single(u => u.UserId == userId).SpecialtyId = specialty;
        public ShiftAssignment Assign(Guid user, Shift shift, DateOnly day)
        {
            var assignment = new ShiftAssignment { ShiftAssignmentId = Guid.NewGuid(), UserId = user, ShiftId = shift.ShiftId, WorkDate = day };
            Store.Values.Add(assignment);
            Store.Values.Add(new StaffZoneAssignment { StaffZoneAssignmentId = Guid.NewGuid(), ShiftAssignmentId = assignment.ShiftAssignmentId, ZoneId = zone.ZoneId, AssignedAt = Now });
            if (user != reserveId && !Store.Values.OfType<ShiftAssignment>().Any(a => a.UserId == reserveId && a.ShiftId == shift.ShiftId && a.WorkDate == day))
                Assign(reserveId, shift, day);
            return assignment;
        }
        public Task<SwapRequestView> Exchange(Guid requester, ShiftAssignment mine, Guid target, string? reason, string? note)
        {
            var date = mine.WorkDate.AddDays(1);
            var shift = Store.Values.OfType<ShiftAssignment>().Any(a => a.UserId == requester && a.WorkDate == date && a.ShiftId == Morning.ShiftId)
                ? Evening : Morning;
            var theirs = Store.Values.OfType<ShiftAssignment>().FirstOrDefault(a => a.UserId == target && a.ShiftId == shift.ShiftId && a.WorkDate == date)
                ?? Assign(target, shift, date);
            return Swaps(requester).Create(new(mine.ShiftAssignmentId, SwapType.Swap, target, theirs.ShiftAssignmentId, reason, note), default);
        }
        public void Unavailable(Guid user, DateOnly day, int fromHour, int toHour)
            => Store.Values.Add(new StaffUnavailability { UnavailabilityId = Guid.NewGuid(), UserId = user, StartAt = Local(day, fromHour), EndAt = Local(day, toHour), CreatedAt = Now });
        public Guid[] Recipients(string type)
        {
            var ids = Store.Values.OfType<Notification>().Where(n => n.NotificationType == type).Select(n => n.NotificationId).ToHashSet();
            return Store.Values.OfType<NotificationRecipient>().Where(r => ids.Contains(r.NotificationId)).Select(r => r.UserId).Distinct().ToArray();
        }
        public ShiftSwaps Swaps(Guid user)
        {
            var account = Store.Values.OfType<UserAccount>().Single(u => u.UserId == user);
            return new(Store, new Current(user, Store.Values.OfType<Role>().Single(r => r.RoleId == account.RoleId).Name), Clock, Calendar, planner, notifier, new SchemaReady());
        }
    }
    private sealed record Current(Guid UserId, string Role) : ICurrentUser;
    private sealed class SchemaReady : IShiftSwapSchema { public Task<bool> Ready(CancellationToken ct) => Task.FromResult(true); }
}
