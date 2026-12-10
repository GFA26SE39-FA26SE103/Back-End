using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Supermarket.Application;
using Supermarket.Infrastructure;
using Supermarket.Infrastructure.Persistence;
using Xunit;
using Db = Supermarket.Infrastructure.Persistence.Scaffolded;

namespace Supermarket.Tests;

public sealed class ActivationLocalDbFactAttribute : FactAttribute
{
    public ActivationLocalDbFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("ONBOARDING_LOCALDB_TEST") != "1")
            Skip = "Opt-in isolated LocalDB test: ONBOARDING_LOCALDB_TEST=1 on Windows. Never uses shared Main/Dev.";
    }
}
[Trait("Category", "SqlIntegration")]
public sealed class AccountActivationSqlTests
{
    [ActivationLocalDbFact]
    public async Task MigrationIsRepeatableAndCredentialTransitionsAreAtomicOnRealSqlServer()
    {
        await using var world = await World.Create();
        using var db = world.Context(); var records = new SqlAccountOnboardingStore(db);
        Assert.True(await records.Available(default));
        Assert.Null(await records.Get(world.Admin, default));
        var original = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.UserId == world.Admin);
        Assert.Equal("ACTIVE", original.Status);
        Assert.Equal("legacy-admin-hash", original.PasswordHash);
        var (user, state) = world.NewUser();
        await records.Create(user, state, world.Admin, default);
        Assert.Equal(AccountOnboarding.PendingActivation, (await db.UserAccounts.AsNoTracking().SingleAsync(x => x.UserId == user.UserId)).Status);
        Assert.Equal(state.ExpiresAt, (await records.Get(user.UserId, default))!.ExpiresAt);
        Assert.False(await records.Complete(user.UserId, state.CredentialStamp, user.PasswordHash.ToLowerInvariant(), "new-hash", state.IssuedAt.AddMinutes(1), default));
        Assert.False(await records.Complete(user.UserId, state.CredentialStamp, user.PasswordHash, "new-hash", state.ExpiresAt, default));
        var nextHash = AccountOnboarding.TemporaryHashPrefix + world.Passwords.Hash("reissued-password!");
        var next = state with { CredentialStamp = PasswordCredentialStamp.FromHash(nextHash), IssuedAt = state.IssuedAt.AddMinutes(1), ExpiresAt = state.ExpiresAt.AddMinutes(1) };
        var replacement = new Supermarket.Domain.UserAccount { UserId = user.UserId, PasswordHash = nextHash };
        Assert.True(await records.Reissue(replacement, user.PasswordHash, next, world.Admin, default));
        await records.EmailStatus(user.UserId, state.CredentialStamp, "SENT", default);
        Assert.Equal("PENDING", (await records.Get(user.UserId, default))!.EmailStatus);
        await records.EmailStatus(user.UserId, next.CredentialStamp, "SENT", default);
        Assert.Equal("SENT", (await records.Get(user.UserId, default))!.EmailStatus);
        Assert.False(await records.Complete(user.UserId, state.CredentialStamp, user.PasswordHash, "new-hash", next.IssuedAt.AddMinutes(1), default));
        await world.Sql($"UPDATE dbo.UserAccount SET updated_at='2026-12-10T10:02:00' WHERE user_id='{user.UserId}'");
        Assert.True(await records.Complete(user.UserId, next.CredentialStamp, nextHash, world.Passwords.Hash("private-new-password!"), next.IssuedAt.AddMinutes(1), default));
        Assert.Null(await records.Get(user.UserId, default));
        var saved = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.UserId == user.UserId);
        Assert.Equal("ACTIVE", saved.Status);
        Assert.True(saved.UpdatedAt > next.IssuedAt.AddMinutes(1));
        Assert.True(world.Passwords.Verify(saved.PasswordHash, "private-new-password!"));
        Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.EntityId == user.UserId && x.Action == "SET_INITIAL_PASSWORD"));
        Assert.False(await records.Complete(user.UserId, next.CredentialStamp, nextHash, "replay", next.IssuedAt.AddMinutes(2), default));
    }

    [ActivationLocalDbFact]
    public async Task RecoveryActivatesAPendingAccountAndAuditFailureRollsEverythingBack()
    {
        await using var world = await World.Create();
        using var db = world.Context(); var records = new SqlAccountOnboardingStore(db);
        var (user, state) = world.NewUser(); await records.Create(user, state, world.Admin, default);
        var recovery = new EfAtomicPasswordResetStore(db, records);
        await world.Sql("ALTER TABLE dbo.AuditLog ADD CONSTRAINT TestRejectResetAudit CHECK(action <> 'RESET_PASSWORD')");
        await Assert.ThrowsAsync<DbUpdateException>(() => recovery.Replace(user.UserId, user.Email, user.PasswordHash, "replacement", state.ExpiresAt.AddHours(1), default));
        db.ChangeTracker.Clear();
        var stillPending = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.UserId == user.UserId);
        Assert.Equal(AccountOnboarding.PendingActivation, stillPending.Status); Assert.Equal(user.PasswordHash, stillPending.PasswordHash);
        Assert.NotNull(await records.Get(user.UserId, default));
        await world.Sql("ALTER TABLE dbo.AuditLog DROP CONSTRAINT TestRejectResetAudit");
        Assert.True(await recovery.Replace(user.UserId, user.Email, user.PasswordHash, "replacement", state.ExpiresAt.AddHours(1), default));
        Assert.Null(await records.Get(user.UserId, default));
        Assert.Equal("ACTIVE", (await db.UserAccounts.AsNoTracking().SingleAsync(x => x.UserId == user.UserId)).Status);
    }

    [ActivationLocalDbFact]
    public async Task ConcurrentSetupRequestsHaveExactlyOneWinner()
    {
        await using var world = await World.Create();
        using var setup = world.Context(); var records = new SqlAccountOnboardingStore(setup);
        var (user, state) = world.NewUser(); await records.Create(user, state, world.Admin, default);
        using var first = world.Context(); using var second = world.Context();
        var results = await Task.WhenAll(new SqlAccountOnboardingStore(first).Complete(user.UserId, state.CredentialStamp, user.PasswordHash, "first", state.IssuedAt.AddMinutes(1), default),
            new SqlAccountOnboardingStore(second).Complete(user.UserId, state.CredentialStamp, user.PasswordHash, "second", state.IssuedAt.AddMinutes(1), default));
        Assert.Single(results, x => x);
        Assert.Equal(1, await setup.AuditLogs.CountAsync(x => x.EntityId == user.UserId && x.Action == "SET_INITIAL_PASSWORD"));
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly string name = "OnboardingTest_" + Guid.NewGuid().ToString("N");
        private const string Server = "Server=(localdb)\\MSSQLLocalDB;Integrated Security=true;Encrypt=false;TrustServerCertificate=true;";
        public Guid Admin { get; } = Guid.NewGuid();
        private Guid Role { get; } = Guid.NewGuid();
        public PasswordService Passwords { get; } = new();
        public Db.AppDbContext Context() => new(new DbContextOptionsBuilder<Db.AppDbContext>().UseSqlServer(Server + "Database=" + name).Options);
        public static async Task<World> Create()
        {
            var w = new World();
            try
            {
                await using var master = new SqlConnection(Server + "Database=master"); await master.OpenAsync();
                await new SqlCommand($"CREATE DATABASE [{w.name}]", master).ExecuteNonQueryAsync();
                await w.Sql("""
                    CREATE TABLE dbo.Role(role_id uniqueidentifier PRIMARY KEY,name nvarchar(50) NOT NULL,description nvarchar(255) NULL);
                    CREATE TABLE dbo.UserAccount(user_id uniqueidentifier PRIMARY KEY,code nvarchar(50) NOT NULL UNIQUE,role_id uniqueidentifier NOT NULL REFERENCES dbo.Role(role_id),
                      specialty_id uniqueidentifier NULL,email nvarchar(255) NOT NULL UNIQUE,password_hash nvarchar(500) NOT NULL,full_name nvarchar(150) NOT NULL,
                      status nvarchar(20) NOT NULL CONSTRAINT CK_UserAccount_Status CHECK(status IN ('ACTIVE','DISABLED')),
                      phone nvarchar(50) NULL,created_at datetime2(3) NOT NULL,updated_at datetime2(3) NOT NULL);
                    CREATE TABLE dbo.AuditLog(audit_log_id uniqueidentifier PRIMARY KEY,user_id uniqueidentifier NULL REFERENCES dbo.UserAccount(user_id),
                      action nvarchar(100) NOT NULL,entity_type nvarchar(100) NOT NULL,entity_id uniqueidentifier NULL,old_values_json nvarchar(max) NULL,
                      new_values_json nvarchar(max) NULL,reason nvarchar(1000) NULL,ip_address nvarchar(50) NULL,created_at datetime2(3) NOT NULL,result_status nvarchar(20) NULL);
                    """);
                await w.Sql($"INSERT dbo.Role(role_id,name) VALUES ('{w.Role}','ADMIN'); INSERT dbo.UserAccount(user_id,code,role_id,email,password_hash,full_name,status,created_at,updated_at) VALUES ('{w.Admin}','LEGACY','{w.Role}','legacy@example.test','legacy-admin-hash','Legacy','ACTIVE',SYSUTCDATETIME(),SYSUTCDATETIME());");
                var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "account_activation_v23.sql"));
                await w.Sql(script); await w.Sql(script);
                return w;
            }
            catch { await w.DisposeAsync(); throw; }
        }
        public (Supermarket.Domain.UserAccount, OnboardingState) NewUser()
        {
            var id = Guid.NewGuid(); var now = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
            var hash = AccountOnboarding.TemporaryHashPrefix + Passwords.Hash("temporary-password!");
            var user = new Supermarket.Domain.UserAccount { UserId = id, Code = Supermarket.Domain.UserAccount.CodeFor(id),
                Email = id.ToString("N") + "@example.test", FullName = "O'Brien", RoleId = Role, PasswordHash = hash, Status = AccountOnboarding.PendingActivation };
            return (user, new(id, PasswordCredentialStamp.FromHash(hash), now, now.AddHours(24), null, "PENDING"));
        }
        public async Task Sql(string sql) {
            await using var connection = new SqlConnection(Server + "Database=" + name); await connection.OpenAsync();
            await new SqlCommand(sql, connection) { CommandTimeout = 30 }.ExecuteNonQueryAsync();
        }
        public async ValueTask DisposeAsync()
        {
            // Identifier is generated here, never taken from env/user input; restrict cleanup to this unique fixture.
            if (!name.StartsWith("OnboardingTest_", StringComparison.Ordinal) || name.Length != 47) throw new InvalidOperationException("Unexpected test database name.");
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(Server + "Database=master"); await master.OpenAsync();
            await new SqlCommand($"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END", master).ExecuteNonQueryAsync();
        }
    }
}
