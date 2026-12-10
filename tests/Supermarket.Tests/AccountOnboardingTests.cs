using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Supermarket.Application;
using Supermarket.Domain;
using Supermarket.Infrastructure;
using Supermarket.Infrastructure.PasswordRecovery;
using Xunit;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Tests;

public sealed class AccountOnboardingTests
{
    [Theory, InlineData("STAFF"), InlineData("ADMIN"), InlineData("OPERATOR"), InlineData("MANAGER")]
    public async Task CreateGeneratesA24HourCredentialAndLoginReturnsOnlyAPasswordSetupProof(string role)
    {
        var w = new World(role);
        var view = await w.Create();
        var user = Assert.Single(w.Users.Values.OfType<UserAccount>());
        var mail = Assert.Single(w.Mail.Messages);
        Assert.Equal(role, mail.Role);
        Assert.True(w.Passwords.Verify(user.PasswordHash, mail.Password));
        Assert.False(w.Passwords.Verify(user.PasswordHash, "ignored-legacy-password!"));
        Assert.True(view.MustChangePassword);
        Assert.Equal(w.Clock.UtcNow.AddHours(24), view.TemporaryPasswordExpiresAt);
        Assert.Equal("SENT", view.InvitationEmailStatus);
        var login = await w.Accounts.Login(new(view.Email, mail.Password), default);
        Assert.True(login.PasswordChangeRequired);
        Assert.Empty(login.AccessToken);
        Assert.NotNull(w.Tokens.Read(login.PasswordChangeToken!));
        Assert.Equal(0, w.Issuer.Calls);
        Assert.DoesNotContain(mail.Password, JsonSerializer.Serialize(view));
        Assert.DoesNotContain(user.PasswordHash, JsonSerializer.Serialize(login));
    }
    [Fact]
    public async Task CompletingSetupInvalidatesTemporaryPasswordAndProofAndAllowsNormalLogin()
    {
        var w = new World(); var view = await w.Create();
        var temp = w.Mail.Messages.Single().Password;
        var proof = (await w.Accounts.Login(new(view.Email, temp), default)).PasswordChangeToken!;
        await w.Service.Complete(new(proof, "my-private-password!", "my-private-password!"), default);
        Assert.False(await w.Service.Pending(view.UserId, default));
        await Assert.ThrowsAsync<AppError>(() => w.Accounts.Login(new(view.Email, temp), default));
        var normal = await w.Accounts.Login(new(view.Email, "my-private-password!"), default);
        Assert.False(normal.PasswordChangeRequired);
        Assert.Equal("normal-access", normal.AccessToken);
        await Assert.ThrowsAsync<AppError>(() => w.Service.Complete(new(proof, "other-private-password!", "other-private-password!"), default));
        Assert.Contains(view.UserId, w.Notices.Changes);
        Assert.False((await w.Service.Describe(view, default)).MustChangePassword);
    }
    [Theory, InlineData(-1, true), InlineData(0, false), InlineData(1, false)]
    public async Task TemporaryCredentialExpiresAtTheExact24HourBoundary(int milliseconds, bool valid)
    {
        var w = new World(); var view = await w.Create();
        w.Clock.UtcNow = view.TemporaryPasswordExpiresAt!.Value.AddMilliseconds(milliseconds);
        var request = new LoginRequest(view.Email, w.Mail.Messages.Single().Password);
        if (valid) Assert.True((await w.Accounts.Login(request, default)).PasswordChangeRequired);
        else Assert.Equal("TEMP_PASSWORD_EXPIRED", (await Assert.ThrowsAsync<AppError>(() => w.Accounts.Login(request, default))).Code);
    }
    [Theory, InlineData("short!", "short!"), InlineData("abcdefgh", "abcdefgh"), InlineData("abcdefg ", "abcdefg "), InlineData("valid-new!", "different!")]
    public async Task InvalidNewPasswordsDoNotConsumeTheSetupProof(string password, string confirm)
    {
        var w = new World(); var view = await w.Create();
        var proof = (await w.Accounts.Login(new(view.Email, w.Mail.Messages.Single().Password), default)).PasswordChangeToken!;
        await Assert.ThrowsAsync<DomainException>(() => w.Service.Complete(new(proof, password, confirm), default));
        Assert.True(await w.Service.Pending(view.UserId, default));
        await w.Service.Complete(new(proof, "a-valid-new-password!", "a-valid-new-password!"), default);
    }
    [Fact]
    public async Task TemporaryPasswordCannotBeChosenAsTheNewPassword()
    {
        var w = new World(); var view = await w.Create(); var temp = w.Mail.Messages.Single().Password;
        var proof = (await w.Accounts.Login(new(view.Email, temp), default)).PasswordChangeToken!;
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Service.Complete(new(proof, temp, temp), default));
        Assert.Equal("PASSWORD_UNCHANGED", error.Code);
    }
    [Fact]
    public async Task SetupProofExpiresAfterTenMinutesButTheTemporaryCredentialCanStartANewSession()
    {
        var w = new World(); var view = await w.Create(); var temp = w.Mail.Messages.Single().Password;
        var proof = (await w.Accounts.Login(new(view.Email, temp), default)).PasswordChangeToken!;
        w.Clock.UtcNow = w.Clock.UtcNow.AddMinutes(10);
        Assert.Equal("INITIAL_PASSWORD_INVALID", (await Assert.ThrowsAsync<AppError>(() => w.Service.Complete(new(proof, "my-new-password!", "my-new-password!"), default))).Code);
        Assert.True((await w.Accounts.Login(new(view.Email, temp), default)).PasswordChangeRequired);
    }
    [Theory, InlineData("STAFF"), InlineData("ADMIN"), InlineData("OPERATOR"), InlineData("MANAGER")]
    public async Task ResendRotatesTheCredentialAndRevokesEarlierSetupProofs(string role)
    {
        var w = new World(role); var view = await w.Create(); var old = w.Mail.Messages.Single().Password;
        var proof = (await w.Accounts.Login(new(view.Email, old), default)).PasswordChangeToken!;
        Assert.Equal(429, (await Assert.ThrowsAsync<AppError>(() => w.Service.Resend(view.UserId, default))).Status);
        w.Clock.UtcNow = w.Clock.UtcNow.AddMinutes(1);
        await w.Service.Resend(view.UserId, default);
        var latest = w.Mail.Messages.Last().Password;
        Assert.Equal(role, w.Mail.Messages.Last().Role);
        Assert.NotEqual(old, latest);
        await Assert.ThrowsAsync<AppError>(() => w.Accounts.Login(new(view.Email, old), default));
        await Assert.ThrowsAsync<AppError>(() => w.Service.Complete(new(proof, "my-new-password!", "my-new-password!"), default));
        Assert.True((await w.Accounts.Login(new(view.Email, latest), default)).PasswordChangeRequired);
        Assert.Equal(w.Clock.UtcNow.AddHours(24), (await w.Service.Describe(view, default)).TemporaryPasswordExpiresAt);
    }
    [Fact]
    public async Task ResendUsesTheAccountsCurrentRoleAfterAnAdminChangesIt()
    {
        var w = new World("STAFF"); var view = await w.Create();
        var role = new Role { RoleId = Guid.NewGuid(), Name = "OPERATOR" };
        w.Users.Values.Add(role);
        w.Users.Values.OfType<UserAccount>().Single().RoleId = role.RoleId;
        w.Clock.UtcNow = w.Clock.UtcNow.AddMinutes(1);
        await w.Service.Resend(view.UserId, default);
        Assert.Equal("OPERATOR", w.Mail.Messages.Last().Role);
    }
    [Fact]
    public async Task MailFailureKeepsARecoverableAccountAndDoesNotClaimDelivery()
    {
        var w = new World(); w.Mail.Fail = true;
        var view = await w.Create();
        Assert.Equal("UNCONFIRMED", view.InvitationEmailStatus);
        Assert.True(view.MustChangePassword);
        Assert.Single(w.Users.Values.OfType<UserAccount>());
        w.Mail.Fail = false; w.Clock.UtcNow = w.Clock.UtcNow.AddMinutes(1);
        await w.Service.Resend(view.UserId, default);
        Assert.Equal("SENT", (await w.Service.Describe(view, default)).InvitationEmailStatus);
    }
    [Theory, InlineData("legacy"), InlineData("completed"), InlineData("disabled")]
    public async Task CannotReissueAnExistingNormalOrDisabledAccount(string scenario)
    {
        var w = new World(); var view = await w.Create();
        if (scenario == "legacy") w.Records.States.Clear();
        if (scenario == "completed") w.Records.States[view.UserId] = w.Records.States[view.UserId] with { CompletedAt = w.Clock.UtcNow };
        if (scenario == "disabled") w.Users.Values.OfType<UserAccount>().Single().Status = "DISABLED";
        w.Clock.UtcNow = w.Clock.UtcNow.AddMinutes(2);
        Assert.Equal("INVITATION_NOT_PENDING", (await Assert.ThrowsAsync<AppError>(() => w.Service.Resend(view.UserId, default))).Code);
    }
    [Fact]
    public async Task DisablingCreationDoesNotBypassTheLoginGateForPendingAccounts()
    {
        var w = new World(); var view = await w.Create(); w.Options.Enabled = false;
        Assert.True((await w.Accounts.Login(new(view.Email, w.Mail.Messages.Single().Password), default)).PasswordChangeRequired);
    }
    [Fact]
    public async Task DisablingAndReenablingAnAccountDoesNotActivateItOrExtendTheDeadline()
    {
        var w = new World(); w.Users.Values.Add(new Role { RoleId = Guid.NewGuid(), Name = "ADMIN" });
        var view = await w.Create();
        Assert.Equal("DISABLED", (await w.Accounts.Status(view.UserId, false, default)).Status);
        await Assert.ThrowsAsync<AppError>(() => w.Accounts.Login(new(view.Email, w.Mail.Messages.Single().Password), default));
        var enabled = await w.Accounts.Status(view.UserId, true, default);
        Assert.Equal(AccountOnboarding.PendingActivation, enabled.Status);
        Assert.Equal(view.TemporaryPasswordExpiresAt, enabled.TemporaryPasswordExpiresAt);
        Assert.True((await w.Accounts.Login(new(view.Email, w.Mail.Messages.Single().Password), default)).PasswordChangeRequired);
    }
    [Fact]
    public async Task LegacyAccountsStillLogInNormallyWithoutAnOnboardingRecord()
    {
        var w = new World();
        w.Users.Values.Add(new UserAccount { UserId = Guid.NewGuid(), Email = "legacy@example.test", FullName = "Legacy",
            RoleId = w.Role.RoleId, Status = "ACTIVE", PasswordHash = w.Passwords.Hash("legacy-password!") });
        var response = await w.Accounts.Login(new("legacy@example.test", "legacy-password!"), default);
        Assert.False(response.PasswordChangeRequired); Assert.Equal(1, w.Issuer.Calls);
        Assert.Empty(w.Mail.Messages);
    }
    [Fact]
    public void SetupProofsCannotBeUsedAsEmailRecoveryTokens()
    {
        var provider = new EphemeralDataProtectionProvider();
        var first = new ProtectedInitialPasswordTokens(provider); var reset = new ProtectedResetTokens(provider);
        var ticket = new PasswordResetTicket(Guid.NewGuid(), "user@example.test", new string('a', 64), DateTime.UtcNow.AddMinutes(10));
        Assert.Null(reset.Read(first.Create(ticket))); Assert.Null(first.Read(reset.Create(ticket)));
    }
    [Theory, InlineData(true, 1), InlineData(false, 0)]
    public async Task InitialPasswordChangeNoticesRespectOnboardingEvenWhenForgotPasswordIsDisabled(bool enabled, int expected)
    {
        var w = new PasswordRecoveryTests.World(); w.Options.Enabled = false;
        var recovery = new Supermarket.Application.PasswordRecovery(w.Store, w.Writer, w.Passwords, w.Tokens,
            w.Queue, w.Mail, w.Clock, w.Options, new AccountOnboardingOptions { Enabled = enabled });
        await recovery.Deliver(new(ChangedUserId: w.Account.UserId), default);
        Assert.Equal(expected, w.Mail.Changed.Count);
        Assert.Empty(w.Mail.Resets);
    }
    [Fact]
    public async Task HttpCreateReturnsNoPasswordAndResendRejectsNonAdmins()
    {
        var w = new World();
        await using var baseFactory = new SetupOverviewTests.Factory(w.Users);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s => {
            s.AddScoped<AccountOnboarding>();
            s.PostConfigure<AccountOnboardingOptions>(o => o.Enabled = true);
            s.RemoveAll<IAccountOnboardingStore>(); s.AddSingleton<IAccountOnboardingStore>(w.Records);
            s.RemoveAll<IAccountInvitationMail>(); s.AddSingleton<IAccountInvitationMail>(w.Mail);
            s.RemoveAll<IClock>(); s.AddSingleton<IClock>(w.Clock);
        }));
        using var client = factory.CreateClient(); client.DefaultRequestHeaders.Add("X-Test-Role", "ADMIN");
        var response = await client.PostAsJsonAsync("/api/users", new { email = "new@example.test", fullName = "New user", roleId = w.Role.RoleId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(w.Mail.Messages.Single().Password, body);
        var view = (await response.Content.ReadFromJsonAsync<UserView>())!;
        Assert.True(view.MustChangePassword);
        Assert.Equal(AccountOnboarding.PendingActivation, view.Status);
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = view.Email, password = w.Mail.Messages.Single().Password });
        var challenge = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.True(challenge.PasswordChangeRequired); Assert.Empty(challenge.AccessToken);
        Assert.True(login.Headers.CacheControl?.NoStore);
        var complete = await client.PostAsJsonAsync("/api/auth/first-password", new {
            token = challenge.PasswordChangeToken, password = "my-private-password!", confirmPassword = "my-private-password!" });
        Assert.Equal(HttpStatusCode.NoContent, complete.StatusCode);
        var normal = await client.PostAsJsonAsync("/api/auth/login", new { email = view.Email, password = "my-private-password!" });
        var session = (await normal.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.False(session.PasswordChangeRequired); Assert.NotEmpty(session.AccessToken); Assert.Equal("ACTIVE", session.User.Status);
        client.DefaultRequestHeaders.Remove("X-Test-Role"); client.DefaultRequestHeaders.Add("X-Test-Role", "STAFF");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/users/{view.UserId}/resend-invitation", null)).StatusCode);
    }
    [Theory, InlineData(false), InlineData(true)]
    public async Task PendingAdminDoesNotAllowDisablingOrDemotingTheLastActiveAdmin(bool demote)
    {
        var w = new World("ADMIN"); var pending = await w.Create();
        var active = new UserAccount { UserId = Guid.NewGuid(), Email = "active@example.test", FullName = "Active admin",
            RoleId = w.Role.RoleId, Status = "ACTIVE", PasswordHash = w.Passwords.Hash("active-admin!") };
        var otherRole = new Role { RoleId = Guid.NewGuid(), Name = "OPERATOR" };
        w.Users.Values.Add(active); w.Users.Values.Add(otherRole);
        var error = await Assert.ThrowsAsync<DomainException>(() => demote
            ? w.Accounts.Update(active.UserId, new(active.FullName, otherRole.RoleId), default)
            : w.Accounts.Status(active.UserId, false, default));
        Assert.Equal("LAST_ACTIVE_ADMIN", error.Code);
        Assert.Equal("ACTIVE", active.Status); Assert.Equal(w.Role.RoleId, active.RoleId);
        Assert.Equal(AccountOnboarding.PendingActivation, w.Users.Values.OfType<UserAccount>().Single(x => x.UserId == pending.UserId).Status);
    }

    [Theory, InlineData(59999, false), InlineData(60000, true), InlineData(60001, true)]
    public async Task InvitationResendOpensAtExactlySixtySeconds(int milliseconds, bool allowed)
    {
        var w = new World(); var view = await w.Create();
        var user = w.Users.Values.OfType<UserAccount>().Single(); var originalHash = user.PasswordHash;
        w.Clock.UtcNow = w.Clock.UtcNow.AddMilliseconds(milliseconds);
        if (allowed)
        {
            await w.Service.Resend(view.UserId, default);
            Assert.Equal(2, w.Mail.Messages.Count); Assert.NotEqual(originalHash, user.PasswordHash);
            Assert.Equal(w.Clock.UtcNow.AddHours(24), (await w.Service.Describe(view, default)).TemporaryPasswordExpiresAt);
        }
        else
        {
            var error = await Assert.ThrowsAsync<AppError>(() => w.Service.Resend(view.UserId, default));
            Assert.Equal(("INVITATION_COOLDOWN", 429), (error.Code, error.Status));
            Assert.Single(w.Mail.Messages); Assert.Equal(originalHash, user.PasswordHash);
            Assert.Equal(view.TemporaryPasswordExpiresAt, (await w.Service.Describe(view, default)).TemporaryPasswordExpiresAt);
        }
    }

    [Theory, InlineData(7, 400), InlineData(8, 204), InlineData(128, 204), InlineData(129, 400)]
    public async Task FirstPasswordHttpEnforcesLengthBoundariesWithoutConsumingARejectedProof(int length, int expectedStatus)
    {
        var w = new World();
        await using var baseFactory = new SetupOverviewTests.Factory(w.Users);
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s => {
            s.AddScoped<AccountOnboarding>(); s.PostConfigure<AccountOnboardingOptions>(o => o.Enabled = true);
            s.RemoveAll<IAccountOnboardingStore>(); s.AddSingleton<IAccountOnboardingStore>(w.Records);
            s.RemoveAll<IAccountInvitationMail>(); s.AddSingleton<IAccountInvitationMail>(w.Mail);
            s.RemoveAll<IClock>(); s.AddSingleton<IClock>(w.Clock);
        }));
        var view = await w.Create();
        using var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = view.Email, password = w.Mail.Messages.Single().Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var challenge = (await login.Content.ReadFromJsonAsync<LoginResponse>())!;
        Assert.True(challenge.PasswordChangeRequired); Assert.Empty(challenge.AccessToken);
        var password = new string('a', length - 1) + "!";
        var response = await client.PostAsJsonAsync("/api/auth/first-password", new { token = challenge.PasswordChangeToken, password, confirmPassword = password });
        Assert.Equal((HttpStatusCode)expectedStatus, response.StatusCode);
        if (expectedStatus != 204)
        {
            Assert.True(await w.Service.Pending(view.UserId, default));
            Assert.Equal(AccountOnboarding.PendingActivation, w.Users.Values.OfType<UserAccount>().Single().Status);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/auth/first-password", new {
                token = challenge.PasswordChangeToken, password = "valid-private-password!", confirmPassword = "valid-private-password!" })).StatusCode);
        }
        else Assert.True(w.Passwords.Verify(w.Users.Values.OfType<UserAccount>().Single().PasswordHash, password));
        Assert.Equal("ACTIVE", w.Users.Values.OfType<UserAccount>().Single().Status);
    }

    private sealed class World
    {
        public MonitoringSetupTests.MemoryStore Users { get; } = new();
        public StaffTaskTests.Clock Clock { get; } = new() { UtcNow = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc) };
        public PasswordService Passwords { get; } = new();
        public AccountOnboardingOptions Options { get; } = new() { Enabled = true };
        public Mail Mail { get; } = new();
        public Issuer Issuer { get; } = new();
        public PasswordRecoveryTests.Queue Notices { get; } = new();
        public ProtectedInitialPasswordTokens Tokens { get; } = new(new EphemeralDataProtectionProvider());
        public Role Role { get; }
        public Records Records { get; }
        public AccountOnboarding Service { get; }
        public Accounts Accounts { get; }
        public World(string role = "OPERATOR") {
            Role = new() { RoleId = Guid.NewGuid(), Name = role }; Users.Values.Add(Role);
            Records = new(Users);
            var current = new MonitoringSetupTests.User("ADMIN");
            Service = new(Users, Records, current, Passwords, Tokens, Mail, Clock, Options, Notices);
            Accounts = new(Users, current, Passwords, Issuer, Service);
        }
        public Task<UserView> Create() => Service.Create(new("new@example.test", "ignored-legacy-password!", "New user", Role.RoleId), default);
    }
    private sealed class Issuer : ITokenIssuer {
        public int Calls;
        public LoginResponse Issue(UserView user, string hash) { Calls++; return new("normal-access", DateTime.UtcNow.AddHours(1), user); }
    }
    private sealed class Mail : IAccountInvitationMail {
        public List<(string Email, string Password, string Role)> Messages { get; } = new(); public bool Fail;
        public Task Send(string email, string name, string password, string url, string roleName, CancellationToken ct) {
            if (Fail) throw new InvalidOperationException("private transport failure");
            Messages.Add((email, password, roleName)); return Task.CompletedTask;
        }
    }
    private sealed class Records(MonitoringSetupTests.MemoryStore users) : IAccountOnboardingStore {
        public Dictionary<Guid, OnboardingState> States { get; } = new();
        public Task<bool> Available(CancellationToken ct) => Task.FromResult(true);
        public Task<OnboardingState?> Get(Guid id, CancellationToken ct) => Task.FromResult(States.GetValueOrDefault(id));
        public Task<List<OnboardingState>> List(CancellationToken ct) => Task.FromResult(States.Values.ToList());
        public Task Create(UserAccount user, OnboardingState state, Guid actor, CancellationToken ct) { users.Values.Add(user); States.Add(user.UserId, state); return Task.CompletedTask; }
        public Task<bool> Reissue(UserAccount user, string expected, OnboardingState state, Guid actor, CancellationToken ct) {
            var saved = users.Values.OfType<UserAccount>().Single(x => x.UserId == user.UserId);
            if (saved.PasswordHash != expected || States[saved.UserId].CompletedAt is not null) return Task.FromResult(false);
            saved.PasswordHash = user.PasswordHash; States[user.UserId] = state; return Task.FromResult(true);
        }
        public Task<bool> Complete(Guid id, string stamp, string expected, string hash, DateTime now, CancellationToken ct) {
            lock (States) {
                var user = users.Values.OfType<UserAccount>().Single(x => x.UserId == id); var state = States[id];
                if (state.CompletedAt is not null || state.CredentialStamp != stamp || state.ExpiresAt <= now || user.PasswordHash != expected || user.Status != AccountOnboarding.PendingActivation) return Task.FromResult(false);
                user.PasswordHash = hash; user.Status = "ACTIVE"; States[id] = state with { CompletedAt = now }; return Task.FromResult(true);
            }
        }
        public Task EmailStatus(Guid id, string stamp, string status, CancellationToken ct) { if (States[id].CredentialStamp == stamp) States[id] = States[id] with { EmailStatus = status }; return Task.CompletedTask; }
        public Task CompleteAfterRecovery(Guid id, DateTime now, CancellationToken ct) { if (States.TryGetValue(id, out var state)) States[id] = state with { CompletedAt = now }; return Task.CompletedTask; }
    }
}
