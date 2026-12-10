using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed class PasswordRecoveryOptions
{
    public bool Enabled { get; set; }
    public string ResetPageUrl { get; set; } = "https://supermarketops.kitsuracloud.com/reset-password";
    public int TokenLifetimeMinutes { get; set; } = 15;
    public int RequestCooldownSeconds { get; set; } = 60;
}

public sealed record ForgotPasswordRequest([Required, EmailAddress, MaxLength(255)] string Email);
public sealed record ResetTokenRequest([Required, MaxLength(4096)] string Token);
public sealed record ResetPasswordRequest([Required, MaxLength(4096)] string Token,
    [Required, MinLength(8), MaxLength(128)] string Password,
    [Required, MaxLength(128)] string ConfirmPassword);
public sealed record ResetTokenView(DateTime ExpiresAt, DateTime ServerTime);
public sealed record PasswordResetTicket(Guid UserId, string Email, string CredentialStamp, DateTime ExpiresAt);
public sealed record RecoveryMailJob(string? Email = null, Guid? ChangedUserId = null);
public enum RecoveryQueueResult { Queued, Cooldown, Full }

public interface IPasswordResetTokens
{
    string Create(PasswordResetTicket ticket);
    PasswordResetTicket? Read(string token);
}
public interface IPasswordRecoveryQueue
{
    RecoveryQueueResult Request(string normalizedEmail);
    bool PasswordChanged(Guid userId);
}
public interface IPasswordRecoveryMail
{
    Task SendReset(string email, string link, int lifetimeMinutes, CancellationToken ct);
    Task SendPasswordChanged(string email, CancellationToken ct);
}
public interface IAtomicPasswordResetStore
{
    /// <summary>Compare-and-replace the active account's exact hash and email, plus audit, in one SQL transaction.</summary>
    Task<bool> Replace(Guid userId, string email, string expectedHash, string replacementHash, DateTime now, CancellationToken ct);
}

public static class PasswordCredentialStamp
{
    // A one-way digest of the salted stored hash; never put that hash itself in a JWT or reset ticket.
    public static string FromHash(string hash) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hash)));
    public static bool Matches(string? stamp, string hash)
        => stamp is { Length: 64 } && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(stamp), Encoding.UTF8.GetBytes(FromHash(hash)));
}

public sealed class PasswordRecovery(ISetupStore store, IAtomicPasswordResetStore writer, IPasswordService passwords,
    IPasswordResetTokens tokens, IPasswordRecoveryQueue queue, IPasswordRecoveryMail mail, IClock clock, PasswordRecoveryOptions options,
    AccountOnboardingOptions? onboardingOptions = null)
{
    public void Request(ForgotPasswordRequest request)
    {
        Available();
        var email = request.Email?.Trim().ToLowerInvariant() ?? "";
        if (email.Length > 255 || !new EmailAddressAttribute().IsValid(email))
            throw new ApplicationException("INVALID_EMAIL", "Enter a valid email address.", 400);
        // No account lookup or mail call in the public request: unknown and disabled accounts take the same path.
        if (queue.Request(email) == RecoveryQueueResult.Full)
            throw new ApplicationException("PASSWORD_RECOVERY_BUSY", "Please try again in a few minutes.", 503);
    }

    public async Task<ResetTokenView> Validate(string token, CancellationToken ct)
    {
        Available();
        var (ticket, _) = await Resolve(token, ct);
        return new(ticket.ExpiresAt, clock.UtcNow);
    }

    public async Task Reset(ResetPasswordRequest request, CancellationToken ct)
    {
        Available();
        var (_, account) = await Resolve(request.Token, ct);
        Rules.Password(request.Password);
        if (request.Password != request.ConfirmPassword)
            throw new ApplicationException("PASSWORD_CONFIRMATION_MISMATCH", "The two passwords do not match.", 400);
        var changed = await writer.Replace(account.UserId, account.Email, account.PasswordHash,
            passwords.Hash(request.Password), clock.UtcNow, ct);
        if (!changed) throw InvalidLink();
        // The password is already committed. A full notification queue must not turn this into a reported reset failure.
        queue.PasswordChanged(account.UserId);
    }

    public async Task Deliver(RecoveryMailJob job, CancellationToken ct)
    {
        if (job.ChangedUserId is { } id)
        {
            if (!options.Enabled && onboardingOptions?.Enabled != true) return;
            var changed = await store.Find<UserAccount>(id, ct);
            if (changed?.Status == "ACTIVE") await mail.SendPasswordChanged(changed.Email, ct);
            return;
        }
        if (!options.Enabled) return;
        var account = (await store.List<UserAccount>(u => u.Email == job.Email, ct)).SingleOrDefault();
        if (account?.Status is not ("ACTIVE" or AccountOnboarding.PendingActivation)) return;
        var ticket = new PasswordResetTicket(account.UserId, account.Email,
            PasswordCredentialStamp.FromHash(account.PasswordHash), clock.UtcNow.AddMinutes(options.TokenLifetimeMinutes));
        var token = tokens.Create(ticket);
        // URL fragments are not sent to the web host in HTTP requests or Referer headers.
        var link = new UriBuilder(options.ResetPageUrl) { Fragment = "token=" + Uri.EscapeDataString(token) }.Uri.AbsoluteUri;
        await mail.SendReset(account.Email, link, options.TokenLifetimeMinutes, ct);
    }

    private sealed record RecoveryAccount(Guid UserId, string Email, string PasswordHash);
    private async Task<(PasswordResetTicket Ticket, RecoveryAccount Account)> Resolve(string token, CancellationToken ct)
    {
        var ticket = string.IsNullOrWhiteSpace(token) || token.Length > 4096 ? null : tokens.Read(token);
        if (ticket is null || ticket.ExpiresAt <= clock.UtcNow) throw InvalidLink();
        var account = await store.Find<UserAccount>(ticket.UserId, ct);
        if (account?.Status is not ("ACTIVE" or AccountOnboarding.PendingActivation)) throw InvalidLink();
        var snapshot = new RecoveryAccount(account.UserId, account.Email, account.PasswordHash);
        if (snapshot.Email != ticket.Email || !PasswordCredentialStamp.Matches(ticket.CredentialStamp, snapshot.PasswordHash)) throw InvalidLink();
        return (ticket, snapshot);
    }
    private void Available()
    {
        if (!options.Enabled) throw new ApplicationException("PASSWORD_RECOVERY_UNAVAILABLE", "Password recovery is temporarily unavailable. Contact your administrator.", 503);
    }
    private static ApplicationException InvalidLink() => new("RESET_LINK_INVALID", "This reset link has expired or is no longer valid. Request a new link.", 400);
}
