using System.Data;
using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure.Persistence.Scaffolded;
using AppError = Supermarket.Application.ApplicationException;
using DomainUser = Supermarket.Domain.UserAccount;
using Task = System.Threading.Tasks.Task;

namespace Supermarket.Infrastructure.Persistence;

// Explicit SQL adapter for V23 UserAccount activation columns. Generated EF scaffold is not hand-edited.
public sealed class SqlAccountOnboardingStore(AppDbContext db) : IAccountOnboardingStore
{
    public async Task<bool> Available(CancellationToken ct)
        => await db.Database.SqlQueryRaw<int>("SELECT CASE WHEN COL_LENGTH(N'dbo.UserAccount',N'temporary_password_expires_at') IS NOT NULL AND COL_LENGTH(N'dbo.UserAccount',N'temporary_password_issued_at') IS NOT NULL AND COL_LENGTH(N'dbo.UserAccount',N'invitation_email_status') IS NOT NULL THEN 1 ELSE 0 END AS Value").SingleAsync(ct) == 1;
    private IQueryable<Row> Query() => db.Database.SqlQueryRaw<Row>(
        "SELECT user_id AS UserId, password_hash AS PasswordHash, temporary_password_issued_at AS IssuedAt, temporary_password_expires_at AS ExpiresAt, invitation_email_status AS EmailStatus FROM dbo.UserAccount WHERE temporary_password_issued_at IS NOT NULL");
    public async Task<OnboardingState?> Get(Guid userId, CancellationToken ct)
        => !await Available(ct) ? null : (await Query().SingleOrDefaultAsync(x => x.UserId == userId, ct))?.State();
    public async Task<List<OnboardingState>> List(CancellationToken ct)
        => !await Available(ct) ? [] : (await Query().ToListAsync(ct)).Select(x => x.State()).ToList();
    public async Task Create(DomainUser user, OnboardingState state, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        Audit(user.UserId, user.FullName, actor, "CREATE_ACCOUNT_INVITATION", state.IssuedAt);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT dbo.UserAccount(user_id,code,role_id,specialty_id,email,full_name,password_hash,status,created_at,updated_at,
                    temporary_password_issued_at,temporary_password_expires_at,invitation_email_status)
                VALUES ({user.UserId},{user.Code},{user.RoleId},{user.SpecialtyId},{user.Email},{user.FullName},{user.PasswordHash},
                    'PENDING_ACTIVATION',{state.IssuedAt},{state.IssuedAt},{state.IssuedAt},{state.ExpiresAt},'PENDING')
                """, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
        { throw new AppError("DUPLICATE", "An account with this email already exists."); }
        catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number is 2601 or 2627)
        { throw new AppError("DUPLICATE", "An account with this email already exists."); }
        finally { db.ChangeTracker.Clear(); }
    }
    public async Task<bool> Reissue(DomainUser user, string expectedHash, OnboardingState state, Guid actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var cutoff = state.IssuedAt.AddSeconds(-60);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.UserAccount SET password_hash={user.PasswordHash}, updated_at=CASE WHEN updated_at>={state.IssuedAt} THEN DATEADD(millisecond,1,updated_at) ELSE {state.IssuedAt} END,
                temporary_password_issued_at={state.IssuedAt},temporary_password_expires_at={state.ExpiresAt},invitation_email_status='PENDING'
            WHERE user_id={user.UserId} AND status='PENDING_ACTIVATION'
                AND password_hash COLLATE Latin1_General_100_BIN2={expectedHash}
                AND temporary_password_issued_at<={cutoff}
            """, ct);
        if (changed != 1) return false;
        Audit(user.UserId, user.FullName, actor, "RESEND_ACCOUNT_INVITATION", state.IssuedAt);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
    public async Task<bool> Complete(Guid id, string stamp, string expectedHash, string replacementHash, DateTime now, CancellationToken ct)
    {
        if (!PasswordCredentialStamp.Matches(stamp, expectedHash)) return false;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE dbo.UserAccount SET password_hash={replacementHash},updated_at=CASE WHEN updated_at>={now} THEN DATEADD(millisecond,1,updated_at) ELSE {now} END,status='ACTIVE',
                temporary_password_issued_at=NULL,temporary_password_expires_at=NULL,invitation_email_status=NULL
            WHERE user_id={id} AND status='PENDING_ACTIVATION'
                AND password_hash COLLATE Latin1_General_100_BIN2={expectedHash} AND temporary_password_expires_at>{now}
            """, ct);
        if (changed != 1) return false;
        var name = await db.UserAccounts.Where(u => u.UserId == id).Select(u => u.FullName).SingleAsync(ct);
        Audit(id, name, id, "SET_INITIAL_PASSWORD", now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
    public async Task EmailStatus(Guid id, string stamp, string status, CancellationToken ct)
    {
        var state = await Get(id, ct);
        if (state is null || state.CredentialStamp != stamp) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.UserAccount SET invitation_email_status={status} WHERE user_id={id} AND status='PENDING_ACTIVATION' AND temporary_password_issued_at={state.IssuedAt}", ct);
    }
    public async Task CompleteAfterRecovery(Guid id, DateTime now, CancellationToken ct)
    {
        if (await Available(ct))
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.UserAccount SET status='ACTIVE',updated_at=DATEADD(millisecond,1,updated_at),temporary_password_issued_at=NULL,temporary_password_expires_at=NULL,invitation_email_status=NULL WHERE user_id={id} AND status='PENDING_ACTIVATION'", ct);
    }
    private void Audit(Guid id, string name, Guid actor, string action, DateTime now) => db.AuditLogs.Add(new AuditLog {
        AuditLogId = Guid.NewGuid(), UserId = actor, EntityId = id, EntityType = "UserAccount", Action = action,
        NewValuesJson = System.Text.Json.JsonSerializer.Serialize(new { entityName = name }),
        ResultStatus = "SUCCESS", CreatedAt = now, Reason = "Account onboarding credential transition." });
    public sealed class Row
    {
        public Guid UserId { get; set; }
        public string PasswordHash { get; set; } = "";
        public DateTime IssuedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public string? EmailStatus { get; set; }
        public OnboardingState State() => new(UserId, PasswordCredentialStamp.FromHash(PasswordHash), DateTime.SpecifyKind(IssuedAt, DateTimeKind.Utc),
            DateTime.SpecifyKind(ExpiresAt, DateTimeKind.Utc), null, EmailStatus ?? "PENDING");
    }
}
