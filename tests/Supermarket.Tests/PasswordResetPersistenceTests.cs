using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Supermarket.Infrastructure.Persistence;
using Supermarket.Infrastructure.Persistence.Scaffolded;
using Xunit;

namespace Supermarket.Tests;

/// <summary>Disposable in-memory SQL only; no team SQL Server connection, migrations or scaffold changes.</summary>
public sealed class PasswordResetPersistenceTests
{
    [Fact]
    public async System.Threading.Tasks.Task ExactCompareAndReplaceCommitsOnePasswordAndOneSanitizedAudit()
    {
        await using var connection = await Open();
        var user = Guid.NewGuid();
        await Seed(connection, user);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var writer = new EfAtomicPasswordResetStore(db);
        Assert.False(await writer.Replace(user, "OWNER@example.test", "CaseSensitiveHash", "new-hash", DateTime.UtcNow, default));
        Assert.False(await writer.Replace(user, "owner@example.test", "casesensitivehash", "new-hash", DateTime.UtcNow, default));
        Assert.True(await writer.Replace(user, "owner@example.test", "CaseSensitiveHash", "new-hash", DateTime.UtcNow, default));
        Assert.False(await writer.Replace(user, "owner@example.test", "CaseSensitiveHash", "another-hash", DateTime.UtcNow, default));
        var audit = Assert.Single(await db.AuditLogs.AsNoTracking().ToListAsync());
        Assert.Equal((user, "RESET_PASSWORD", "SUCCESS"), (audit.UserId, audit.Action, audit.ResultStatus));
        Assert.Null(audit.OldValuesJson);
        Assert.Equal("""{"entityName":"Account Owner"}""", audit.NewValuesJson);
        await using var read = connection.CreateCommand(); read.CommandText = "SELECT password_hash FROM UserAccount";
        Assert.Equal("new-hash", await read.ExecuteScalarAsync());
    }

    [Fact]
    public async System.Threading.Tasks.Task AuditFailureRollsBackPasswordAndDisabledAccountCannotReset()
    {
        await using var connection = await Open(); var user = Guid.NewGuid(); await Seed(connection, user);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var writer = new EfAtomicPasswordResetStore(db);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE UserAccount SET status = 'DISABLED'"; await command.ExecuteNonQueryAsync();
        Assert.False(await writer.Replace(user, "owner@example.test", "CaseSensitiveHash", "new-hash", DateTime.UtcNow, default));
        command.CommandText = "UPDATE UserAccount SET status = 'ACTIVE'; DROP TABLE AuditLog"; await command.ExecuteNonQueryAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => writer.Replace(user, "owner@example.test", "CaseSensitiveHash", "new-hash", DateTime.UtcNow, default));
        command.CommandText = "SELECT password_hash FROM UserAccount";
        Assert.Equal("CaseSensitiveHash", await command.ExecuteScalarAsync());
    }

    private static async System.Threading.Tasks.Task<SqliteConnection> Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        connection.CreateCollation("Latin1_General_100_BIN2", string.CompareOrdinal);
        await using var command = connection.CreateCommand();
        // Handwritten isolated fixture DDL, not EF code-first schema creation.
        command.CommandText = """
            CREATE TABLE UserAccount (user_id TEXT PRIMARY KEY, email TEXT NOT NULL COLLATE NOCASE,
                full_name TEXT NOT NULL, password_hash TEXT NOT NULL COLLATE NOCASE, status TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE AuditLog (audit_log_id TEXT PRIMARY KEY, user_id TEXT, action TEXT NOT NULL,
                entity_type TEXT NOT NULL, entity_id TEXT, old_values_json TEXT, new_values_json TEXT,
                reason TEXT, ip_address TEXT, created_at TEXT NOT NULL, result_status TEXT);
            """;
        await command.ExecuteNonQueryAsync(); return connection;
    }
    private static async System.Threading.Tasks.Task Seed(SqliteConnection connection, Guid user)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO UserAccount VALUES ($id, 'owner@example.test', 'Account Owner', 'CaseSensitiveHash', 'ACTIVE', '2026-12-10')";
        command.Parameters.AddWithValue("$id", user); await command.ExecuteNonQueryAsync();
    }
}
