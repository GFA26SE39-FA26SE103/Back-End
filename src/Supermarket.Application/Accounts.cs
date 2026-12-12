using Supermarket.Domain;
namespace Supermarket.Application;

public sealed class Accounts(ISetupStore store, ICurrentUser current, IPasswordService passwords, ITokenIssuer tokens, AccountOnboarding? onboarding = null)
{
    public async Task<LoginResponse> Login(LoginRequest request, CancellationToken ct)
    {
        string email = request.Email.Trim().ToLowerInvariant();
        var user = (await store.List<UserAccount>(u => u.Email == email, ct)).SingleOrDefault();
        if (user is null || user.Status is not ("ACTIVE" or AccountOnboarding.PendingActivation) || !passwords.Verify(user.PasswordHash, request.Password))
        {
            await AuditFailedLogin(email, user, ct);
            throw new ApplicationException("INVALID_CREDENTIALS", "Email or password is invalid.", 401);
        }
        var view = await View(user, ct);
        if (AccountOnboarding.IsTemporary(user.PasswordHash) || user.Status == AccountOnboarding.PendingActivation)
        {
            var challenge = onboarding is null ? null : await onboarding.Challenge(user, view, ct);
            return challenge ?? throw new ApplicationException("INITIAL_PASSWORD_INVALID", "Ask your administrator to send a new account invitation.", 403);
        }
        return tokens.Issue(view, user.PasswordHash);
    }
    public const string LoginFailedAction = "LOGIN_FAILED";

    public async Task<LoginResponse> Renew(string? credentialStamp, CancellationToken ct)
    {
        var user = await store.Find<UserAccount>(current.UserId, ct);
        if (user?.Status != "ACTIVE" || AccountOnboarding.IsTemporary(user.PasswordHash)
            || !PasswordCredentialStamp.Matches(credentialStamp, user.PasswordHash))
            throw new ApplicationException("SESSION_EXPIRED", "Sign in again.", 401);
        var view = await View(user, ct);
        if (view.Role != current.Role)
            throw new ApplicationException("SESSION_EXPIRED", "Sign in again.", 401);
        return tokens.Issue(view, user.PasswordHash);
    }

    /// <summary>
    /// Records a failed sign-in (BR-59): action, the typed e-mail, the matched account if any and the time; never the password.
    /// Best effort: an audit write failure must not change the public INVALID_CREDENTIALS response.
    /// </summary>
    private async Task AuditFailedLogin(string email, UserAccount? user, CancellationToken ct)
    {
        try
        {
            await store.Transaction(async () =>
            {
                await store.Add(new AuditLog
                {
                    AuditLogId = Guid.NewGuid(), UserId = user?.UserId, Action = LoginFailedAction, EntityType = "UserAccount",
                    EntityId = user?.UserId, NewValuesJson = System.Text.Json.JsonSerializer.Serialize(new { entityName = user?.FullName, email = email.Length <= 255 ? email : email[..255] }),
                    CreatedAt = DateTime.UtcNow, ResultStatus = "FAILED"
                }, ct);
                return 0;
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException) { }
    }

    public async Task<UserView> Me(CancellationToken ct) => await View(UseCase.Found(await store.Find<UserAccount>(current.UserId, ct)), ct);
    public Task<List<Role>> Roles(CancellationToken ct)
    {
        UseCase.Admin(current);
        return store.List<Role>(ct: ct);
    }
    public async Task<StaffSpecialtyView[]> Specialties(CancellationToken ct)
    {
        UseCase.Admin(current);
        return (await store.List<StaffSpecialty>(ct: ct)).OrderBy(s => s.Code)
            .Select(s => new StaffSpecialtyView(s.SpecialtyId, s.Code, s.Name, s.Description)).ToArray();
    }
    public async Task<List<UserView>> List(CancellationToken ct)
    {
        UseCase.Admin(current);
        var roles = await store.List<Role>(ct: ct);
        var specialties = (await store.List<StaffSpecialty>(ct: ct)).ToDictionary(s => s.SpecialtyId);
        var users = await store.List<UserAccount>(ct: ct);
        var views = users.Select(u => View(u, roles.Single(r => r.RoleId == u.RoleId), specialties.GetValueOrDefault(u.SpecialtyId ?? Guid.Empty))).ToList();
        return onboarding is null || !onboarding.Enabled && !users.Any(u => AccountOnboarding.IsTemporary(u.PasswordHash)) ? views : await onboarding.Describe(views, ct);
    }
    public Task<UserView> Create(CreateUserRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        if (onboarding?.Enabled == true) return onboarding.Create(request, ct);
        if (request.Password is null) throw new ApplicationException("ACCOUNT_ONBOARDING_UNAVAILABLE", "Account invitations are not available yet. Contact your administrator.", 503);
        return store.Transaction(async () =>
        {
            var email = Rules.Text(request.Email, 255, "Email").ToLowerInvariant();
            Rules.Require(new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(email), "INVALID_EMAIL", "Email is invalid.");
            Rules.Password(request.Password);
            UseCase.Unique((await store.List<UserAccount>(u => u.Email == email, ct)).Count > 0);
            var role = UseCase.Found(await store.Find<Role>(request.RoleId, ct));
            var specialty = await Specialty(role, request.SpecialtyId, ct);
            var userId = Guid.NewGuid();
            var user = new UserAccount { UserId = userId, Code = UserAccount.CodeFor(userId), Email = email, FullName = Rules.Text(request.FullName, 150, "FullName"),
                RoleId = request.RoleId, SpecialtyId = specialty?.SpecialtyId, PasswordHash = passwords.Hash(request.Password), Status = "ACTIVE" };
            await store.Add(user, ct);
            return await View(user, ct);
        }, ct);
    }
    public Task<UserView> Update(Guid id, UpdateUserRequest request, CancellationToken ct) => Change(id, request, null, ct);
    public Task<UserView> Status(Guid id, bool enabled, CancellationToken ct) => Change(id, null, enabled ? "ACTIVE" : "DISABLED", ct);
    private Task<UserView> Change(Guid id, UpdateUserRequest? request, string? status, CancellationToken ct)
    {
        UseCase.Admin(current);
        return store.Transaction(async () =>
        {
            var user = UseCase.Found(await store.Find<UserAccount>(id, ct));
            var oldRole = UseCase.Found(await store.Find<Role>(user.RoleId, ct));
            var newRole = UseCase.Found(await store.Find<Role>(request?.RoleId ?? user.RoleId, ct));
            var admin = (await store.List<Role>(r => r.Name == "ADMIN", ct)).Single();
            var activeCount = (await store.List<UserAccount>(u => u.RoleId == admin.RoleId && u.Status == "ACTIVE", ct)).Count;
            Rules.ProtectAdmin(oldRole.Name == "ADMIN" && user.Status == "ACTIVE", newRole.Name == "ADMIN" && (status ?? user.Status) == "ACTIVE", activeCount);
            user.RoleId = newRole.RoleId;
            if (request is not null)
                user.SpecialtyId = (await Specialty(newRole, request.SpecialtyId, ct))?.SpecialtyId;
            else if (newRole.Name != "STAFF")
                user.SpecialtyId = null;
            user.Status = status == "ACTIVE" && AccountOnboarding.IsTemporary(user.PasswordHash) ? AccountOnboarding.PendingActivation : status ?? user.Status;
            if (request is not null)
                user.FullName = Rules.Text(request.FullName, 150, "FullName");
            await store.Update(user, ct);
            return await View(user, ct);
        }, ct);
    }
    private async Task<UserView> View(UserAccount u, CancellationToken ct)
    {
        var role = UseCase.Found(await store.Find<Role>(u.RoleId, ct));
        var specialty = u.SpecialtyId is { } id ? await store.Find<StaffSpecialty>(id, ct) : null;
        var view = View(u, role, specialty);
        return onboarding is null || !onboarding.Enabled && !AccountOnboarding.IsTemporary(u.PasswordHash) ? view : await onboarding.Describe(view, ct);
    }
    private static UserView View(UserAccount u, Role role, StaffSpecialty? specialty)
        => new(u.UserId, u.Email, u.FullName, u.RoleId, role.Name, u.Status, specialty?.SpecialtyId, specialty?.Code, specialty?.Name);
    private async Task<StaffSpecialty?> Specialty(Role role, Guid? specialtyId, CancellationToken ct)
    {
        if (role.Name != "STAFF")
        {
            Rules.Require(specialtyId is null, "SPECIALTY_NOT_ALLOWED", "Only STAFF accounts can have a StaffSpecialty.");
            return null;
        }
        return specialtyId is { } id ? UseCase.Found(await store.Find<StaffSpecialty>(id, ct)) : null;
    }
}
