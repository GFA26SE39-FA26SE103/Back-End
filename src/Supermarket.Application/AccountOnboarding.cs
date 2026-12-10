using System.Security.Cryptography;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed class AccountOnboardingOptions
{
    public bool Enabled { get; set; }
    public string LoginPageUrl { get; set; } = "https://supermarketops.kitsuracloud.com/login";
}
public sealed record OnboardingState(Guid UserId, string CredentialStamp, DateTime IssuedAt,
    DateTime ExpiresAt, DateTime? CompletedAt, string EmailStatus);
public interface IAccountOnboardingStore
{
    Task<bool> Available(CancellationToken ct);
    Task<OnboardingState?> Get(Guid userId, CancellationToken ct);
    Task<List<OnboardingState>> List(CancellationToken ct);
    Task Create(UserAccount user, OnboardingState state, Guid actor, CancellationToken ct);
    Task<bool> Reissue(UserAccount user, string expectedHash, OnboardingState state, Guid actor, CancellationToken ct);
    Task<bool> Complete(Guid id, string stamp, string expectedHash, string replacementHash, DateTime now, CancellationToken ct);
    Task EmailStatus(Guid id, string stamp, string status, CancellationToken ct);
    // Enlists in the password-reset writer's current transaction.
    Task CompleteAfterRecovery(Guid id, DateTime now, CancellationToken ct);
}
public interface IInitialPasswordTokens
{
    string Create(PasswordResetTicket ticket);
    PasswordResetTicket? Read(string token);
}
public interface IAccountInvitationMail
{
    Task Send(string email, string fullName, string temporaryPassword, string loginUrl, string roleName, CancellationToken ct);
}

public sealed class AccountOnboarding(ISetupStore users, IAccountOnboardingStore records, ICurrentUser current,
    IPasswordService passwords, IInitialPasswordTokens tokens, IAccountInvitationMail mail, IClock clock,
    AccountOnboardingOptions options, IPasswordRecoveryQueue notices)
{
    public bool Enabled => options.Enabled;
    // A marker makes older APIs reject temporary credentials and avoids new-schema queries for legacy logins.
    public const string TemporaryHashPrefix = "ONBOARDING$";
    public const string PendingActivation = "PENDING_ACTIVATION";
    public static bool IsTemporary(string hash) => hash.StartsWith(TemporaryHashPrefix, StringComparison.Ordinal);
    private async Task Ready(CancellationToken ct)
    {
        if (!Enabled || !await records.Available(ct))
            throw new ApplicationException("ACCOUNT_ONBOARDING_UNAVAILABLE", "Account invitations are not available yet. Contact your administrator.", 503);
    }
    public async Task<UserView> Create(CreateUserRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        await Ready(ct);
        var email = Rules.Text(request.Email, 255, "Email").ToLowerInvariant();
        Rules.Require(new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(email), "INVALID_EMAIL", "Enter a valid email address.");
        UseCase.Unique((await users.List<UserAccount>(u => u.Email == email, ct)).Count > 0);
        var role = UseCase.Found(await users.Find<Role>(request.RoleId, ct));
        Rules.Require(role.Name == "STAFF" || request.SpecialtyId is null, "SPECIALTY_NOT_ALLOWED", "Only Staff accounts can have a specialty.");
        var specialty = request.SpecialtyId is { } id ? UseCase.Found(await users.Find<StaffSpecialty>(id, ct)) : null;
        var password = TemporaryPassword();
        var userId = Guid.NewGuid();
        var user = new UserAccount { UserId = userId, Code = UserAccount.CodeFor(userId), Email = email,
            FullName = Rules.Text(request.FullName, 150, "FullName"), RoleId = role.RoleId, SpecialtyId = specialty?.SpecialtyId,
            PasswordHash = TemporaryHashPrefix + passwords.Hash(password), Status = PendingActivation, CreatedAt = clock.UtcNow, UpdatedAt = clock.UtcNow };
        var state = NewState(user);
        await records.Create(user, state, current.UserId, ct);
        await Deliver(user, state, password, role.Name, ct);
        return await Describe(new UserView(user.UserId, user.Email, user.FullName, user.RoleId, role.Name, user.Status,
            specialty?.SpecialtyId, specialty?.Code, specialty?.Name), ct);
    }
    public async Task Resend(Guid id, CancellationToken ct)
    {
        UseCase.Admin(current);
        await Ready(ct);
        var user = UseCase.Found(await users.Find<UserAccount>(id, ct));
        var old = await records.Get(id, ct);
        if (user.Status != PendingActivation || old is null || old.CompletedAt is not null || !IsTemporary(user.PasswordHash)
            || !PasswordCredentialStamp.Matches(old.CredentialStamp, user.PasswordHash))
            throw new ApplicationException("INVITATION_NOT_PENDING", "Only active accounts awaiting their first password change can receive another invitation.");
        if (old.IssuedAt.AddSeconds(60) > clock.UtcNow)
            throw new ApplicationException("INVITATION_COOLDOWN", "Wait one minute before sending another invitation.", 429);
        var role = UseCase.Found(await users.Find<Role>(user.RoleId, ct));
        var password = TemporaryPassword();
        var expected = user.PasswordHash;
        // Work on a separate snapshot; failed compare-and-replace must not mutate a shared store object.
        var replacement = new UserAccount { UserId = user.UserId, Email = user.Email, FullName = user.FullName,
            PasswordHash = TemporaryHashPrefix + passwords.Hash(password), Status = user.Status };
        var next = NewState(replacement);
        if (!await records.Reissue(replacement, expected, next, current.UserId, ct))
            throw new ApplicationException("CONCURRENT_UPDATE", "This account changed. Refresh the list and try again.");
        await Deliver(replacement, next, password, role.Name, ct);
    }
    private OnboardingState NewState(UserAccount user) => new(user.UserId, PasswordCredentialStamp.FromHash(user.PasswordHash),
        clock.UtcNow, clock.UtcNow.AddHours(24), null, "PENDING");
    private async Task Deliver(UserAccount user, OnboardingState state, string password, string roleName, CancellationToken ct)
    {
        var status = "UNCONFIRMED";
        try { await mail.Send(user.Email, user.FullName, password, options.LoginPageUrl, roleName, ct); status = "SENT"; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception) { /* Raw mail errors may contain credentials. Admin can explicitly reissue. */ }
        try { await records.EmailStatus(user.UserId, state.CredentialStamp, status, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        // A record/connection failure must surface; it must not claim mail delivery was confirmed.
    }
    public async Task<LoginResponse?> Challenge(UserAccount user, UserView view, CancellationToken ct)
    {
        var state = await records.Get(user.UserId, ct);
        if (state is null || state.CompletedAt is not null) return null;
        if (state.ExpiresAt <= clock.UtcNow)
            throw new ApplicationException("TEMP_PASSWORD_EXPIRED", "Your temporary password has expired. Ask your administrator to send a new invitation, or use Forgot password.", 403);
        if (!PasswordCredentialStamp.Matches(state.CredentialStamp, user.PasswordHash))
            throw new ApplicationException("INVALID_CREDENTIALS", "Email or password is invalid.", 401);
        var expiry = new[] { state.ExpiresAt, clock.UtcNow.AddMinutes(10) }.Min();
        var token = tokens.Create(new(user.UserId, user.Email, state.CredentialStamp, expiry));
        return new("", expiry, view with { MustChangePassword = true, TemporaryPasswordExpiresAt = state.ExpiresAt }, true, token);
    }
    public async Task Complete(ResetPasswordRequest request, CancellationToken ct)
    {
        var ticket = tokens.Read(request.Token);
        if (ticket is null || ticket.ExpiresAt <= clock.UtcNow) throw Invalid();
        var user = await users.Find<UserAccount>(ticket.UserId, ct);
        var state = await records.Get(ticket.UserId, ct);
        if (user?.Status != PendingActivation || user.Email != ticket.Email || state is null || state.CompletedAt is not null
            || state.ExpiresAt <= clock.UtcNow || state.CredentialStamp != ticket.CredentialStamp
            || !PasswordCredentialStamp.Matches(ticket.CredentialStamp, user.PasswordHash)) throw Invalid();
        Rules.Password(request.Password);
        Rules.Require(request.Password == request.ConfirmPassword, "PASSWORD_MISMATCH", "The passwords do not match.");
        Rules.Require(!passwords.Verify(user.PasswordHash, request.Password), "PASSWORD_UNCHANGED", "Choose a password different from your temporary password.");
        if (!await records.Complete(user.UserId, ticket.CredentialStamp, user.PasswordHash, passwords.Hash(request.Password), clock.UtcNow, ct)) throw Invalid();
        notices.PasswordChanged(user.UserId);
    }
    public async Task<bool> Pending(Guid id, CancellationToken ct) => await records.Get(id, ct) is { CompletedAt: null };
    public async Task<UserView> Describe(UserView user, CancellationToken ct)
    {
        var state = await records.Get(user.UserId, ct);
        return state is null ? user : user with { MustChangePassword = state.CompletedAt is null,
            TemporaryPasswordExpiresAt = state.CompletedAt is null ? state.ExpiresAt : null, InvitationEmailStatus = state.EmailStatus };
    }
    public async Task<List<UserView>> Describe(List<UserView> users, CancellationToken ct)
    {
        var states = (await records.List(ct)).ToDictionary(x => x.UserId);
        return users.Select(user => states.TryGetValue(user.UserId, out var state) ? user with {
            MustChangePassword = state.CompletedAt is null, TemporaryPasswordExpiresAt = state.CompletedAt is null ? state.ExpiresAt : null,
            InvitationEmailStatus = state.EmailStatus } : user).ToList();
    }
    private static ApplicationException Invalid() => new("INITIAL_PASSWORD_INVALID", "This password setup session is no longer valid. Sign in again with your latest temporary password.", 400);
    public static string TemporaryPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)) + "!a";
}
