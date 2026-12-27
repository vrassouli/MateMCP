using System.Data;
using MateMCP.Api;
using Microsoft.EntityFrameworkCore;

namespace MateMCP.Api.Data;

public static class DatabaseSchemaUpgrade
{
    public static async Task EnsureExternalLoginsAsync(
        ControlPlaneDbContext db,
        string provider,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(provider, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "ExternalLogins" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_ExternalLogins" PRIMARY KEY,
                    "UserAccountId" TEXT NOT NULL,
                    "Provider" TEXT NOT NULL,
                    "ProviderKey" TEXT NOT NULL,
                    "Email" TEXT NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    CONSTRAINT "FK_ExternalLogins_Users_UserAccountId"
                        FOREIGN KEY ("UserAccountId") REFERENCES "Users" ("Id") ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_ExternalLogins_Provider_ProviderKey"
                    ON "ExternalLogins" ("Provider", "ProviderKey");
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_ExternalLogins_UserAccountId_Provider"
                    ON "ExternalLogins" ("UserAccountId", "Provider");
                """,
                cancellationToken);
            return;
        }

        if (string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                IF OBJECT_ID(N'[ExternalLogins]', N'U') IS NULL
                BEGIN
                    CREATE TABLE [ExternalLogins] (
                        [Id] uniqueidentifier NOT NULL,
                        [UserAccountId] uniqueidentifier NOT NULL,
                        [Provider] nvarchar(64) NOT NULL,
                        [ProviderKey] nvarchar(512) NOT NULL,
                        [Email] nvarchar(320) NOT NULL,
                        [CreatedAt] datetimeoffset NOT NULL,
                        CONSTRAINT [PK_ExternalLogins] PRIMARY KEY ([Id]),
                        CONSTRAINT [FK_ExternalLogins_Users_UserAccountId]
                            FOREIGN KEY ([UserAccountId]) REFERENCES [Users] ([Id]) ON DELETE CASCADE
                    );
                END;

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE [name] = N'IX_ExternalLogins_Provider_ProviderKey'
                      AND [object_id] = OBJECT_ID(N'[ExternalLogins]')
                )
                    CREATE UNIQUE INDEX [IX_ExternalLogins_Provider_ProviderKey]
                        ON [ExternalLogins] ([Provider], [ProviderKey]);

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE [name] = N'IX_ExternalLogins_UserAccountId_Provider'
                      AND [object_id] = OBJECT_ID(N'[ExternalLogins]')
                )
                    CREATE UNIQUE INDEX [IX_ExternalLogins_UserAccountId_Provider]
                        ON [ExternalLogins] ([UserAccountId], [Provider]);
                """,
                cancellationToken);
            return;
        }

        throw new InvalidOperationException("Unsupported database provider for schema upgrade.");
    }

    public static async Task EnsureAgentLastUsedAsync(
        ControlPlaneDbContext db,
        string provider,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(provider, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            var connection = db.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;
            if (shouldClose)
                await db.Database.OpenConnectionAsync(cancellationToken);

            try
            {
                var columnExists = false;
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA table_info('Agents');";
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (string.Equals(reader.GetString(1), "LastUsedAt", StringComparison.OrdinalIgnoreCase))
                        {
                            columnExists = true;
                            break;
                        }
                    }
                }

                if (!columnExists)
                {
                    await db.Database.ExecuteSqlRawAsync(
                        "ALTER TABLE \"Agents\" ADD COLUMN \"LastUsedAt\" TEXT NULL;",
                        cancellationToken);
                    await BackfillAgentLastUsedAsync(db, cancellationToken);
                }
            }
            finally
            {
                if (shouldClose)
                    await db.Database.CloseConnectionAsync();
            }

            return;
        }

        if (string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            var connection = db.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;
            if (shouldClose)
                await db.Database.OpenConnectionAsync(cancellationToken);

            try
            {
                bool columnExists;
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT CASE WHEN COL_LENGTH(N'dbo.Agents', N'LastUsedAt') IS NULL THEN 0 ELSE 1 END;";
                    var result = await command.ExecuteScalarAsync(cancellationToken);
                    columnExists = Convert.ToInt32(result) != 0;
                }

                if (!columnExists)
                {
                    await db.Database.ExecuteSqlRawAsync(
                        "ALTER TABLE [dbo].[Agents] ADD [LastUsedAt] datetimeoffset NULL;",
                        cancellationToken);
                    await BackfillAgentLastUsedAsync(db, cancellationToken);
                }
            }
            finally
            {
                if (shouldClose)
                    await db.Database.CloseConnectionAsync();
            }

            return;
        }

        throw new InvalidOperationException("Unsupported database provider for schema upgrade.");
    }

    private static async Task BackfillAgentLastUsedAsync(
        ControlPlaneDbContext db,
        CancellationToken cancellationToken)
    {
        var agents = await db.Agents.ToListAsync(cancellationToken);
        if (agents.Count == 0)
            return;

        var agentsById = agents.ToDictionary(x => x.Id);
        var pendingAgentIds = agentsById.Keys.ToHashSet();

        // Retention caps this stream at 500 runtime events per device; audit Id keeps ordering SQLite-safe.
        await foreach (var request in db.AuditEvents
            .Where(x => x.EventType == "runtime.request" && x.AgentDeviceId != null)
            .OrderByDescending(x => x.Id)
            .AsNoTracking()
            .AsAsyncEnumerable()
            .WithCancellation(cancellationToken))
        {
            var agentId = request.AgentDeviceId!.Value;
            if (!pendingAgentIds.Contains(agentId))
                continue;

            var entry = AgentActivityEndpoints.ToEntry(request);
            if (entry?.Status != "success")
                continue;

            agentsById[agentId].LastUsedAt = entry.CreatedAt;
            pendingAgentIds.Remove(agentId);
            if (pendingAgentIds.Count == 0)
                break;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    public static async Task EnsureAgentApiKeysAsync(
        ControlPlaneDbContext db,
        string provider,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(provider, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "AgentApiKeys" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_AgentApiKeys" PRIMARY KEY,
                    "AgentDeviceId" TEXT NOT NULL,
                    "KeyId" TEXT NOT NULL,
                    "KeyHash" TEXT NOT NULL,
                    "CreatedAt" TEXT NOT NULL,
                    "LastUsedAt" TEXT NULL,
                    "RevokedAt" TEXT NULL,
                    CONSTRAINT "FK_AgentApiKeys_Agents_AgentDeviceId"
                        FOREIGN KEY ("AgentDeviceId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentApiKeys_KeyId"
                    ON "AgentApiKeys" ("KeyId");
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentApiKeys_AgentDeviceId"
                    ON "AgentApiKeys" ("AgentDeviceId");
                """,
                cancellationToken);
            return;
        }

        if (string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                IF OBJECT_ID(N'dbo.AgentApiKeys', N'U') IS NULL
                BEGIN
                    CREATE TABLE [dbo].[AgentApiKeys] (
                        [Id] uniqueidentifier NOT NULL,
                        [AgentDeviceId] uniqueidentifier NOT NULL,
                        [KeyId] nvarchar(32) NOT NULL,
                        [KeyHash] nvarchar(64) NOT NULL,
                        [CreatedAt] datetimeoffset NOT NULL,
                        [LastUsedAt] datetimeoffset NULL,
                        [RevokedAt] datetimeoffset NULL,
                        CONSTRAINT [PK_AgentApiKeys] PRIMARY KEY ([Id]),
                        CONSTRAINT [FK_AgentApiKeys_Agents_AgentDeviceId]
                            FOREIGN KEY ([AgentDeviceId]) REFERENCES [dbo].[Agents] ([Id]) ON DELETE CASCADE
                    );
                END;

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_AgentApiKeys_KeyId' AND [object_id] = OBJECT_ID(N'dbo.AgentApiKeys'))
                    CREATE UNIQUE INDEX [IX_AgentApiKeys_KeyId] ON [dbo].[AgentApiKeys] ([KeyId]);

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_AgentApiKeys_AgentDeviceId' AND [object_id] = OBJECT_ID(N'dbo.AgentApiKeys'))
                    CREATE UNIQUE INDEX [IX_AgentApiKeys_AgentDeviceId]
                        ON [dbo].[AgentApiKeys] ([AgentDeviceId]);
                """,
                cancellationToken);
            return;
        }

        throw new InvalidOperationException("Unsupported database provider for API-key schema upgrade.");
    }
}
