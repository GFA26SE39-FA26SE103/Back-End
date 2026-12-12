using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Infrastructure.Persistence;

public sealed class EfAtomicPasswordResetStore(AppDbContext db, IAccountOnboardingStore? onboarding = null) : IAtomicPasswordResetStore
{
    public async Task<bool> Replace(Guid userId, string email, string expectedHash, string replacementHash, DateTime now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Binary comparisons matter: SQL Server's default collation may treat different hash strings as equal.
        var count = await db.UserAccounts.Where(u => u.UserId == userId && (u.Status == "ACTIVE" || u.Status == AccountOnboarding.PendingActivation)
            && EF.Functions.Collate(u.Email, "Latin1_General_100_BIN2") == email
            && EF.Functions.Collate(u.PasswordHash, "Latin1_General_100_BIN2") == expectedHash)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, replacementHash).SetProperty(u => u.UpdatedAt, now), ct);
        if (count != 1) return false;
        if (onboarding is not null && AccountOnboarding.IsTemporary(expectedHash)) await onboarding.CompleteAfterRecovery(userId, now, ct);
        var name = await db.UserAccounts.Where(u => u.UserId == userId).Select(u => u.FullName).SingleAsync(ct);
        db.AuditLogs.Add(new AuditLog
        {
            AuditLogId = Guid.NewGuid(), UserId = userId, EntityId = userId, EntityType = "UserAccount",
            NewValuesJson = System.Text.Json.JsonSerializer.Serialize(new { entityName = name }),
            Action = "RESET_PASSWORD", ResultStatus = "SUCCESS", CreatedAt = now,
            Reason = "Account owner completed email password recovery."
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
