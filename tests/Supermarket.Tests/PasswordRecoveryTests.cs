using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure;
using Supermarket.Infrastructure.PasswordRecovery;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;
using Recovery = Supermarket.Application.PasswordRecovery;

namespace Supermarket.Tests;

public sealed class PasswordRecoveryTests
{
    [Fact]
    public void PublicRequestQueuesNormalizedEmailWithoutLookingUpAccountsOrSendingMail()
    {
        var w = new World();
        foreach (var email in new[] { " OWNER@example.test ", "missing@example.test" }) w.Service.Request(new(email));
        Assert.Equal(new[] { "owner@example.test", "missing@example.test" }, w.Queue.Emails);
        Assert.Empty(w.Mail.Resets);
        Assert.Equal(w.OldHash, w.Account.PasswordHash);
    }

    [Theory, InlineData("not-an-email"), InlineData("")]
    public void BadEmailIsRejectedBeforeQueuing(string email)
    {
        var w = new World();
        Assert.Equal("INVALID_EMAIL", Assert.Throws<AppError>(() => w.Service.Request(new(email))).Code);
        Assert.Empty(w.Queue.Emails);
    }

    [Fact]
    public async Task DeliveryUsesOnlyTheConfiguredUrlAndNeverSendsForUnknownOrDisabledAccounts()
    {
        var w = new World();
        await w.Service.Deliver(new(Email: "missing@example.test"), default);
        w.Account.Status = "DISABLED";
        await w.Service.Deliver(new(Email: w.Account.Email), default);
        Assert.Empty(w.Mail.Resets);
        w.Account.Status = "ACTIVE";
        await w.Service.Deliver(new(Email: w.Account.Email), default);
        var sent = Assert.Single(w.Mail.Resets);
        var uri = new Uri(sent.Link);
        Assert.Equal("supermarketops.kitsuracloud.com", uri.Host);
        Assert.Equal("/reset-password", uri.AbsolutePath);
        Assert.Empty(uri.Query);
        Assert.StartsWith("#token=", uri.Fragment);
        Assert.DoesNotContain(w.OldHash, sent.Link);
        var ticket = w.Tokens.Read(Uri.UnescapeDataString(uri.Fragment[7..]));
        Assert.Equal(w.Clock.UtcNow.AddMinutes(15), ticket!.ExpiresAt);
        Assert.Equal(15, sent.Minutes);
    }

    [Theory, InlineData(-1), InlineData(0), InlineData(1)]
    public async Task ExpiryIsEnforcedAtTheExactServerBoundary(int secondsRemaining)
    {
        var w = new World();
        var token = w.Token(w.Clock.UtcNow.AddSeconds(secondsRemaining));
        if (secondsRemaining <= 0)
            Assert.Equal("RESET_LINK_INVALID", (await Assert.ThrowsAsync<AppError>(() => w.Service.Validate(token, default))).Code);
        else
        {
            var view = await w.Service.Validate(token, default);
            Assert.Equal(w.Clock.UtcNow, view.ServerTime);
            Assert.Equal(w.Clock.UtcNow.AddSeconds(1), view.ExpiresAt);
        }
        Assert.Equal(w.OldHash, w.Account.PasswordHash);
    }

    [Theory, InlineData(""), InlineData("not-a-token"), InlineData("tampered")]
    public async Task MalformedOrTamperedLinksCannotChangeCredentials(string input)
    {
        var w = new World();
        var token = input == "tampered" ? w.Token()[..^8] + "AAAAAAAA" : input;
        Assert.Equal("RESET_LINK_INVALID", (await Assert.ThrowsAsync<AppError>(() =>
            w.Service.Reset(new(token, "new-password!", "new-password!"), default))).Code);
        Assert.Equal(w.OldHash, w.Account.PasswordHash);
    }

    [Theory, InlineData("email"), InlineData("password"), InlineData("disabled"), InlineData("deleted")]
    public async Task ChangedOrUnavailableAccountInvalidatesIssuedLinks(string change)
    {
        var w = new World(); var token = w.Token();
        if (change == "email") w.Account.Email = "other@example.test";
        if (change == "password") w.Account.PasswordHash = w.Passwords.Hash("changed-password!");
        if (change == "disabled") w.Account.Status = "DISABLED";
        if (change == "deleted") w.Store.Values.Remove(w.Account);
        Assert.Equal("RESET_LINK_INVALID", (await Assert.ThrowsAsync<AppError>(() => w.Service.Validate(token, default))).Code);
    }

    [Fact]
    public async Task SuccessfulResetChangesTheRealHashAndInvalidatesEveryEarlierLink()
    {
        var w = new World(); var token = w.Token(); var other = w.Token();
        await w.Service.Reset(new(token, "new-password!", "new-password!"), default);
        Assert.True(w.Passwords.Verify(w.Account.PasswordHash, "new-password!"));
        Assert.False(w.Passwords.Verify(w.Account.PasswordHash, "old-password!"));
        Assert.Single(w.Writer.Successes);
        Assert.Equal(w.Account.UserId, Assert.Single(w.Queue.Changes));
        foreach (var used in new[] { token, other })
            Assert.Equal("RESET_LINK_INVALID", (await Assert.ThrowsAsync<AppError>(() => w.Service.Validate(used, default))).Code);
        Assert.False(PasswordCredentialStamp.Matches(PasswordCredentialStamp.FromHash(w.OldHash), w.Account.PasswordHash));
    }

    [Theory, InlineData("short!", "short!"), InlineData("nospecialcharacter", "nospecialcharacter"), InlineData("valid-password!", "different!")]
    public async Task InvalidPasswordOrConfirmationDoesNotConsumeTheLink(string password, string confirmation)
    {
        var w = new World(); var token = w.Token();
        await Assert.ThrowsAnyAsync<Exception>(() => w.Service.Reset(new(token, password, confirmation), default));
        Assert.Equal(w.OldHash, w.Account.PasswordHash);
        await w.Service.Validate(token, default);
        Assert.Empty(w.Writer.Successes);
    }

    [Theory, InlineData(7, false), InlineData(8, true), InlineData(128, true), InlineData(129, false)]
    public async Task ResetUsesTheExistingDomainPasswordLengthLimits(int length, bool valid)
    {
        var w = new World(); var token = w.Token(); var password = new string('a', length - 1) + "!";
        if (valid) await w.Service.Reset(new(token, password, password), default);
        else await Assert.ThrowsAnyAsync<Exception>(() => w.Service.Reset(new(token, password, password), default));
        Assert.Equal(valid, w.Writer.Successes.Count == 1);
    }

    [Fact]
    public async Task CompareAndReplaceAllowsOnlyOneConcurrentResetAndPreservesOtherAccountFields()
    {
        var w = new World(); var token = w.Token(); var role = w.Account.RoleId; var specialty = w.Account.SpecialtyId;
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            try { await w.Service.Reset(new(token, "new-password!", "new-password!"), default); return true; }
            catch (AppError e) when (e.Code == "RESET_LINK_INVALID") { return false; }
        })));
        Assert.Equal(1, results.Count(x => x));
        Assert.Single(w.Writer.Successes);
        Assert.Equal((role, specialty, "ACTIVE"), (w.Account.RoleId, w.Account.SpecialtyId, w.Account.Status));
    }

    [Fact]
    public async Task AFailedCompareAndReplaceNeverReportsSuccess()
    {
        var w = new World(); w.Writer.Reject = true;
        Assert.Equal("RESET_LINK_INVALID", (await Assert.ThrowsAsync<AppError>(() =>
            w.Service.Reset(new(w.Token(), "new-password!", "new-password!"), default))).Code);
        Assert.Equal(w.OldHash, w.Account.PasswordHash);
        Assert.Empty(w.Queue.Changes);
    }

    [Fact]
    public async Task DisabledFeatureFailsExplicitlyAndQueueFailureDoesNotUndoACompletedReset()
    {
        var w = new World(); w.Options.Enabled = false;
        Assert.Equal(503, Assert.Throws<AppError>(() => w.Service.Request(new(w.Account.Email))).Status);
        Assert.Equal(503, (await Assert.ThrowsAsync<AppError>(() => w.Service.Validate(w.Token(), default))).Status);
        w.Options.Enabled = true; w.Queue.Full = true;
        Assert.Equal("PASSWORD_RECOVERY_BUSY", Assert.Throws<AppError>(() => w.Service.Request(new(w.Account.Email))).Code);
        await w.Service.Reset(new(w.Token(), "new-password!", "new-password!"), default);
        Assert.Single(w.Writer.Successes);
    }

    [Fact]
    public async Task PasswordChangeNotificationContainsNoPasswordOrResetLink()
    {
        var w = new World();
        await w.Service.Deliver(new(ChangedUserId: w.Account.UserId), default);
        Assert.Equal(w.Account.Email, Assert.Single(w.Mail.Changed));
        Assert.Empty(w.Mail.Resets);
    }

    [Fact]
    public void ProtectedTokensAreRandomizedPurposeBoundAndSurviveAProviderRestartWithTheSameKeyRing()
    {
        var path = Path.Combine(Path.GetTempPath(), "supermarket-recovery-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ticket = new PasswordResetTicket(Guid.NewGuid(), "owner@example.test", PasswordCredentialStamp.FromHash("salted-hash"), DateTime.UtcNow.AddMinutes(15));
            var first = new ProtectedResetTokens(DataProtectionProvider.Create(new DirectoryInfo(path), b => b.SetApplicationName("test")));
            var token = first.Create(ticket);
            Assert.NotEqual(token, first.Create(ticket));
            var restarted = new ProtectedResetTokens(DataProtectionProvider.Create(new DirectoryInfo(path), b => b.SetApplicationName("test")));
            Assert.Equal(ticket, restarted.Read(token));
            var otherApp = new ProtectedResetTokens(DataProtectionProvider.Create(new DirectoryInfo(path), b => b.SetApplicationName("different")));
            Assert.Null(otherApp.Read(token));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public void QueueCooldownAndCapacityAreBoundedAndDoNotDependOnAccountExistence()
    {
        var clock = new StaffTaskTests.Clock { UtcNow = DateTime.UtcNow };
        var queue = new RecoveryMailQueue(clock, new(), NullLogger<RecoveryMailQueue>.Instance);
        Assert.Equal(RecoveryQueueResult.Queued, queue.Request("owner@example.test"));
        Assert.Equal(RecoveryQueueResult.Cooldown, queue.Request("owner@example.test"));
        clock.UtcNow = clock.UtcNow.AddSeconds(60);
        Assert.Equal(RecoveryQueueResult.Queued, queue.Request("owner@example.test"));
        for (var i = 0; i < 254; i++) Assert.Equal(RecoveryQueueResult.Queued, queue.Request($"unknown{i}@example.test"));
        Assert.Equal(RecoveryQueueResult.Full, queue.Request("full@example.test"));
    }

    [Theory, InlineData("owner@gmail.com", "abcd efgh ijkl mnop", true), InlineData("owner@gmail.com", "normal-password", false), InlineData("not-email", "abcdefghijklmnop", false)]
    public void GmailOptionsRequireAMailboxAndAnAppPassword(string username, string password, bool valid)
        => Assert.Equal(valid, new GmailSmtpOptions { Username = username, AppPassword = password }.IsValid());

    [Fact]
    public async Task PublicHttpFlowReturnsGenericAcceptanceValidatesAndResetsWithoutAuthentication()
    {
        var w = new World();
        await using var baseFactory = new SetupOverviewTests.Factory(w.Store);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<PasswordRecoveryOptions>(o => o.Enabled = true);
            services.RemoveAll<IAtomicPasswordResetStore>(); services.AddSingleton<IAtomicPasswordResetStore>(w.Writer);
            services.RemoveAll<IPasswordResetTokens>(); services.AddSingleton<IPasswordResetTokens>(w.Tokens);
            services.RemoveAll<IPasswordRecoveryQueue>(); services.AddSingleton<IPasswordRecoveryQueue>(w.Queue);
            services.RemoveAll<IPasswordRecoveryMail>(); services.AddSingleton<IPasswordRecoveryMail>(w.Mail);
            services.RemoveAll<IClock>(); services.AddSingleton<IClock>(w.Clock);
        }));
        using var client = factory.CreateClient();
        var exists = await client.PostAsJsonAsync("/api/auth/forgot-password", new { email = w.Account.Email });
        var missing = await client.PostAsJsonAsync("/api/auth/forgot-password", new { email = "missing@example.test" });
        Assert.Equal(HttpStatusCode.Accepted, exists.StatusCode);
        Assert.Equal(await exists.Content.ReadAsStringAsync(), await missing.Content.ReadAsStringAsync());
        var token = w.Token();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/reset-password/validate", new { token })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/auth/reset-password", new { token, password = "new-password!", confirmPassword = "new-password!" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/auth/reset-password/validate", new { token })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/auth/reset-password", new { token, password = "new-password!", confirmPassword = "new-password!" })).StatusCode);
        Assert.True(w.Passwords.Verify(w.Account.PasswordHash, "new-password!"));
    }

    internal sealed class World
    {
        public MonitoringSetupTests.MemoryStore Store { get; } = new();
        public StaffTaskTests.Clock Clock { get; } = new() { UtcNow = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc) };
        public PasswordService Passwords { get; } = new();
        public IPasswordResetTokens Tokens { get; } = new ProtectedResetTokens(new EphemeralDataProtectionProvider());
        public Queue Queue { get; } = new();
        public Mail Mail { get; } = new();
        public PasswordRecoveryOptions Options { get; } = new() { Enabled = true };
        public UserAccount Account { get; }
        public string OldHash { get; }
        public Writer Writer { get; }
        public Recovery Service { get; }
        public World()
        {
            OldHash = Passwords.Hash("old-password!");
            Account = new() { UserId = Guid.NewGuid(), RoleId = Guid.NewGuid(), SpecialtyId = Guid.NewGuid(), Email = "owner@example.test", PasswordHash = OldHash };
            Store.Values.Add(Account);
            Writer = new(Account);
            Service = new(Store, Writer, Passwords, Tokens, Queue, Mail, Clock, Options);
        }
        public string Token(DateTime? expires = null) => Tokens.Create(new(Account.UserId, Account.Email,
            PasswordCredentialStamp.FromHash(Account.PasswordHash), expires ?? Clock.UtcNow.AddMinutes(15)));
    }
    internal sealed class Writer(UserAccount account) : IAtomicPasswordResetStore
    {
        private readonly object gate = new();
        public bool Reject { get; set; }
        public List<Guid> Successes { get; } = [];
        public Task<bool> Replace(Guid id, string email, string hash, string replacement, DateTime now, CancellationToken ct)
        {
            lock (gate)
            {
                if (Reject || account.UserId != id || account.Email != email || account.PasswordHash != hash || account.Status != "ACTIVE") return Task.FromResult(false);
                account.PasswordHash = replacement; account.UpdatedAt = now; Successes.Add(id);
                return Task.FromResult(true);
            }
        }
    }
    internal sealed class Queue : IPasswordRecoveryQueue
    {
        public List<string> Emails { get; } = [];
        public List<Guid> Changes { get; } = [];
        public bool Full { get; set; }
        public RecoveryQueueResult Request(string email) { Emails.Add(email); return Full ? RecoveryQueueResult.Full : RecoveryQueueResult.Queued; }
        public bool PasswordChanged(Guid id) { if (Full) return false; Changes.Add(id); return true; }
    }
    internal sealed class Mail : IPasswordRecoveryMail
    {
        public List<(string Email, string Link, int Minutes)> Resets { get; } = [];
        public List<string> Changed { get; } = [];
        public Task SendReset(string email, string link, int minutes, CancellationToken ct) { Resets.Add((email, link, minutes)); return Task.CompletedTask; }
        public Task SendPasswordChanged(string email, CancellationToken ct) { Changed.Add(email); return Task.CompletedTask; }
    }
}
