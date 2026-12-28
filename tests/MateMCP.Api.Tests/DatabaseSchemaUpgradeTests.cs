using System.Text.Json;
using MateMCP.Api.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

public sealed class DatabaseSchemaUpgradeTests
{
    [Fact]
    public async Task EnsureNativeEnrollmentAsync_AddsAuthorizationColumnsAndIndexesToExistingDatabases()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DROP INDEX "IX_Enrollments_NativeRequestHash";
            DROP INDEX "IX_Enrollments_NativeAuthorizationCodeHash";
            ALTER TABLE "Enrollments" DROP COLUMN "NativeRequestHash";
            ALTER TABLE "Enrollments" DROP COLUMN "NativeCodeChallenge";
            ALTER TABLE "Enrollments" DROP COLUMN "NativeCallbackUri";
            ALTER TABLE "Enrollments" DROP COLUMN "NativeStateHash";
            ALTER TABLE "Enrollments" DROP COLUMN "RecoverAgentId";
            ALTER TABLE "Enrollments" DROP COLUMN "NativeAuthorizationCodeHash";
            ALTER TABLE "Enrollments" DROP COLUMN "NativeAuthorizationCodeExpiresAt";
            """);

        await DatabaseSchemaUpgrade.EnsureNativeEnrollmentAsync(db, "sqlite");
        await DatabaseSchemaUpgrade.EnsureNativeEnrollmentAsync(db, "sqlite");

        var columns = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info('Enrollments');";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns.Add(reader.GetString(1));
        }

        Assert.Contains("NativeRequestHash", columns);
        Assert.Contains("NativeCodeChallenge", columns);
        Assert.Contains("NativeCallbackUri", columns);
        Assert.Contains("NativeStateHash", columns);
        Assert.Contains("RecoverAgentId", columns);
        Assert.Contains("NativeAuthorizationCodeHash", columns);
        Assert.Contains("NativeAuthorizationCodeExpiresAt", columns);

        var indexes = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA index_list('Enrollments');";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) indexes.Add(reader.GetString(1));
        }

        Assert.Contains("IX_Enrollments_NativeRequestHash", indexes);
        Assert.Contains("IX_Enrollments_NativeAuthorizationCodeHash", indexes);
    }
    [Fact]
    public async Task EnsureAgentApiKeysAsync_CreatesTheTableAndUniqueIndexesForExistingDatabases()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"AgentApiKeys\";");

        await DatabaseSchemaUpgrade.EnsureAgentApiKeysAsync(db, "sqlite");
        await DatabaseSchemaUpgrade.EnsureAgentApiKeysAsync(db, "sqlite");

        // Also upgrade an already existing hash-only schema.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"AgentApiKeys\" DROP COLUMN \"ProtectedKey\";");
        await DatabaseSchemaUpgrade.EnsureAgentApiKeysAsync(db, "sqlite");
        await DatabaseSchemaUpgrade.EnsureAgentApiKeysAsync(db, "sqlite");
        await using (var columnCommand = connection.CreateCommand())
        {
            columnCommand.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentApiKeys') WHERE name = 'ProtectedKey';";
            Assert.Equal(1L, (long)(await columnCommand.ExecuteScalarAsync())!);
        }

        await using (var tableCommand = connection.CreateCommand())
        {
            tableCommand.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'AgentApiKeys';";
            Assert.Equal(1L, (long)(await tableCommand.ExecuteScalarAsync())!);
        }

        var indexes = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA index_list('AgentApiKeys');";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                indexes.Add(reader.GetString(1));
        }

        Assert.Contains("IX_AgentApiKeys_AgentDeviceId", indexes);
        Assert.Contains("IX_AgentApiKeys_KeyId", indexes);
    }
    [Fact]
    public async Task EnsureAgentLastUsedAsync_AddsColumnAndBackfillsLatestSuccessfulRequest()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var ownerId = Guid.NewGuid();
        var usedDevice = Device("agt_used");
        var neverUsedDevice = Device("agt_never");
        var successfulAt = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

        db.Users.Add(new UserAccount
        {
            Id = ownerId,
            Email = "schema-upgrade@example.test",
            NormalizedEmail = "SCHEMA-UPGRADE@EXAMPLE.TEST",
            PasswordHash = "not-used"
        });
        db.Agents.AddRange(usedDevice, neverUsedDevice);
        db.AuditEvents.AddRange(
            Activity(usedDevice.Id, "runtime.request", "success", successfulAt),
            Activity(usedDevice.Id, "runtime.request", "failure", successfulAt.AddDays(1)),
            Activity(usedDevice.Id, "runtime.connected", "success", successfulAt.AddDays(2)),
            Activity(neverUsedDevice.Id, "runtime.request", "failure", successfulAt.AddDays(3)));
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Agents\" DROP COLUMN \"LastUsedAt\";");

        await DatabaseSchemaUpgrade.EnsureAgentLastUsedAsync(db, "sqlite");
        await DatabaseSchemaUpgrade.EnsureAgentLastUsedAsync(db, "sqlite");

        var restoredUsedDevice = await db.Agents.AsNoTracking().SingleAsync(x => x.Id == usedDevice.Id);
        var restoredNeverUsedDevice = await db.Agents.AsNoTracking().SingleAsync(x => x.Id == neverUsedDevice.Id);

        Assert.Equal(successfulAt, restoredUsedDevice.LastUsedAt);
        Assert.Null(restoredNeverUsedDevice.LastUsedAt);

        AgentDevice Device(string publicId)
            => new()
            {
                PublicId = publicId,
                OwnerId = ownerId,
                Name = publicId,
                Platform = "test",
                CredentialHash = publicId
            };

        static AuditEvent Activity(Guid agentId, string eventType, string status, DateTimeOffset createdAt)
            => new()
            {
                AgentDeviceId = agentId,
                EventType = eventType,
                Detail = JsonSerializer.Serialize(new
                {
                    Version = 1,
                    Status = status,
                    Level = "info",
                    Operation = "tools/call",
                    Message = status == "success" ? "Completed successfully." : "Request failed.",
                    DurationMs = (double?)null,
                    RequestId = (string?)null,
                    Project = (string?)null
                }),
                CreatedAt = createdAt
            };
    }
}
