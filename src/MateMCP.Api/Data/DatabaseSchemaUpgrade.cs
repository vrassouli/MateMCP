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
                    "ProtectedKey" TEXT NULL,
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
            var connection = db.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;
            if (shouldClose)
                await db.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                var columnExists = false;
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA table_info('AgentApiKeys');";
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        if (string.Equals(reader.GetString(1), "ProtectedKey", StringComparison.OrdinalIgnoreCase))
                            columnExists = true;
                }
                if (!columnExists)
                    await db.Database.ExecuteSqlRawAsync(
                        "ALTER TABLE \"AgentApiKeys\" ADD COLUMN \"ProtectedKey\" TEXT NULL;", cancellationToken);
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
            await db.Database.ExecuteSqlRawAsync(
                """
                IF OBJECT_ID(N'dbo.AgentApiKeys', N'U') IS NULL
                BEGIN
                    CREATE TABLE [dbo].[AgentApiKeys] (
                        [Id] uniqueidentifier NOT NULL,
                        [AgentDeviceId] uniqueidentifier NOT NULL,
                        [KeyId] nvarchar(32) NOT NULL,
                        [KeyHash] nvarchar(64) NOT NULL,
                        [ProtectedKey] nvarchar(max) NULL,
                        [CreatedAt] datetimeoffset NOT NULL,
                        [LastUsedAt] datetimeoffset NULL,
                        [RevokedAt] datetimeoffset NULL,
                        CONSTRAINT [PK_AgentApiKeys] PRIMARY KEY ([Id]),
                        CONSTRAINT [FK_AgentApiKeys_Agents_AgentDeviceId]
                            FOREIGN KEY ([AgentDeviceId]) REFERENCES [dbo].[Agents] ([Id]) ON DELETE CASCADE
                    );
                END;

                IF COL_LENGTH(N'dbo.AgentApiKeys', N'ProtectedKey') IS NULL
                    ALTER TABLE [dbo].[AgentApiKeys] ADD [ProtectedKey] nvarchar(max) NULL;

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
    public static async Task EnsureNativeEnrollmentAsync(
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
                var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA table_info('Enrollments');";
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        columns.Add(reader.GetString(1));
                }

                var missingColumns = new (string Name, string Sql)[]
                {
                    ("NativeRequestHash", """ALTER TABLE "Enrollments" ADD COLUMN "NativeRequestHash" TEXT NULL;"""),
                    ("NativeCodeChallenge", """ALTER TABLE "Enrollments" ADD COLUMN "NativeCodeChallenge" TEXT NULL;"""),
                    ("NativeCallbackUri", """ALTER TABLE "Enrollments" ADD COLUMN "NativeCallbackUri" TEXT NULL;"""),
                    ("NativeStateHash", """ALTER TABLE "Enrollments" ADD COLUMN "NativeStateHash" TEXT NULL;"""),
                    ("RecoverAgentId", """ALTER TABLE "Enrollments" ADD COLUMN "RecoverAgentId" TEXT NULL;"""),
                    ("NativeAuthorizationCodeHash", """ALTER TABLE "Enrollments" ADD COLUMN "NativeAuthorizationCodeHash" TEXT NULL;"""),
                    ("NativeAuthorizationCodeExpiresAt", """ALTER TABLE "Enrollments" ADD COLUMN "NativeAuthorizationCodeExpiresAt" TEXT NULL;""")
                };

                foreach (var column in missingColumns.Where(x => !columns.Contains(x.Name)))
                    await db.Database.ExecuteSqlRawAsync(column.Sql, cancellationToken);

                await db.Database.ExecuteSqlRawAsync(
                    """
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_Enrollments_NativeRequestHash"
                        ON "Enrollments" ("NativeRequestHash") WHERE "NativeRequestHash" IS NOT NULL;
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_Enrollments_NativeAuthorizationCodeHash"
                        ON "Enrollments" ("NativeAuthorizationCodeHash") WHERE "NativeAuthorizationCodeHash" IS NOT NULL;
                    """,
                    cancellationToken);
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
            await db.Database.ExecuteSqlRawAsync(
                """
                IF COL_LENGTH(N'dbo.Enrollments', N'NativeRequestHash') IS NULL
                    ALTER TABLE [dbo].[Enrollments] ADD [NativeRequestHash] nvarchar(64) NULL;
                IF COL_LENGTH(N'dbo.Enrollments', N'NativeCodeChallenge') IS NULL
                    ALTER TABLE [dbo].[Enrollments] ADD [NativeCodeChallenge] nvarchar(64) NULL;
                IF COL_LENGTH(N'dbo.Enrollments', N'NativeCallbackUri') IS NULL
                    ALTER TABLE [dbo].[Enrollments] ADD [NativeCallbackUri] nvarchar(256) NULL;
                IF COL_LENGTH(N'dbo.Enrollments', N'NativeStateHash') IS NULL
                    ALTER TABLE [dbo].[Enrollments] ADD [NativeStateHash] nvarchar(64) NULL;
                IF COL_LENGTH(N'dbo.Enrollments', N'RecoverAgentId') IS NULL
                    ALTER TABLE [dbo].[Enrollments] ADD [RecoverAgentId] nvarchar(64) NULL;
                IF COL_LENGTH(N'dbo.Enrollments', N'NativeAuthorizationCodeHash') IS NULL
                    ALTER TABLE [dbo].[Enrollments] ADD [NativeAuthorizationCodeHash] nvarchar(64) NULL;
                IF COL_LENGTH(N'dbo.Enrollments', N'NativeAuthorizationCodeExpiresAt') IS NULL
                    ALTER TABLE [dbo].[Enrollments] ADD [NativeAuthorizationCodeExpiresAt] datetimeoffset NULL;

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_Enrollments_NativeRequestHash' AND [object_id] = OBJECT_ID(N'dbo.Enrollments'))
                    CREATE UNIQUE INDEX [IX_Enrollments_NativeRequestHash]
                        ON [dbo].[Enrollments] ([NativeRequestHash]) WHERE [NativeRequestHash] IS NOT NULL;
                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'IX_Enrollments_NativeAuthorizationCodeHash' AND [object_id] = OBJECT_ID(N'dbo.Enrollments'))
                    CREATE UNIQUE INDEX [IX_Enrollments_NativeAuthorizationCodeHash]
                        ON [dbo].[Enrollments] ([NativeAuthorizationCodeHash]) WHERE [NativeAuthorizationCodeHash] IS NOT NULL;
                """,
                cancellationToken);
            return;
        }

        throw new InvalidOperationException("Unsupported database provider for native enrollment schema upgrade.");
    }

    public static async Task EnsureRuntimeLimitPoliciesAsync(
        ControlPlaneDbContext db,
        string provider,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(provider, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE IF NOT EXISTS "AgentRuntimeLimitPolicies" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_AgentRuntimeLimitPolicies" PRIMARY KEY,
                    "ScopeKey" TEXT NOT NULL,
                    "Scope" TEXT NOT NULL,
                    "AgentDeviceId" TEXT NULL,
                    "ClientKey" TEXT NULL,
                    "MaxConcurrentRequests" INTEGER NULL,
                    "MaxPendingRequests" INTEGER NULL,
                    "RequestsPerMinute" INTEGER NULL,
                    "MaxShellSessions" INTEGER NULL,
                    "MaxConcurrentRequestsPerClient" INTEGER NULL,
                    "MaxPendingRequestsPerClient" INTEGER NULL,
                    "RequestsPerMinutePerClient" INTEGER NULL,
                    "MaxShellSessionsPerClient" INTEGER NULL,
                    "UpdatedAt" TEXT NOT NULL,
                    "UpdatedByUserId" TEXT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentRuntimeLimitPolicies_ScopeKey"
                    ON "AgentRuntimeLimitPolicies" ("ScopeKey");
                CREATE INDEX IF NOT EXISTS "IX_AgentRuntimeLimitPolicies_AgentDeviceId"
                    ON "AgentRuntimeLimitPolicies" ("AgentDeviceId");
                CREATE TABLE IF NOT EXISTS "AgentRuntimeClients" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_AgentRuntimeClients" PRIMARY KEY,
                    "AgentDeviceId" TEXT NOT NULL,
                    "ClientKey" TEXT NOT NULL,
                    "ClientName" TEXT NOT NULL,
                    "FirstSeenAt" TEXT NOT NULL,
                    "LastSeenAt" TEXT NOT NULL
                );
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_AgentRuntimeClients_AgentDeviceId_ClientKey"
                    ON "AgentRuntimeClients" ("AgentDeviceId", "ClientKey");
                """,
                cancellationToken);
            var connection = db.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;
            if (shouldClose) await db.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA table_info('AgentRuntimeLimitPolicies');";
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken)) existing.Add(reader.GetString(1));
                }
                if (!existing.Contains("ShellIdleTimeoutSeconds"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN ShellIdleTimeoutSeconds INTEGER NULL;", cancellationToken);
                if (!existing.Contains("ShellMaxLifetimeSeconds"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN ShellMaxLifetimeSeconds INTEGER NULL;", cancellationToken);
                if (!existing.Contains("ShellMaxOutputChars"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN ShellMaxOutputChars INTEGER NULL;", cancellationToken);
                if (!existing.Contains("ShellMaxInputChars"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN ShellMaxInputChars INTEGER NULL;", cancellationToken);
                if (!existing.Contains("InteractiveLeaseIdleSeconds"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN InteractiveLeaseIdleSeconds INTEGER NULL;", cancellationToken);
                if (!existing.Contains("MaxMcpRequestBytes"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN MaxMcpRequestBytes INTEGER NULL;", cancellationToken);
                if (!existing.Contains("RelayRequestTimeoutSeconds"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN RelayRequestTimeoutSeconds INTEGER NULL;", cancellationToken);
                if (!existing.Contains("AgentReconnectGraceSeconds"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN AgentReconnectGraceSeconds INTEGER NULL;", cancellationToken);
                if (!existing.Contains("MaxCodeModeExecutions"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN MaxCodeModeExecutions INTEGER NULL;", cancellationToken);
                if (!existing.Contains("MaxCodeModeParallelCalls"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN MaxCodeModeParallelCalls INTEGER NULL;", cancellationToken);
                if (!existing.Contains("CodeModeTimeoutSeconds"))
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE AgentRuntimeLimitPolicies ADD COLUMN CodeModeTimeoutSeconds INTEGER NULL;", cancellationToken);
            }
            finally
            {
                if (shouldClose) await db.Database.CloseConnectionAsync();
            }
            return;
        }

        if (string.Equals(provider, "sqlserver", StringComparison.OrdinalIgnoreCase))
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                IF OBJECT_ID(N'[AgentRuntimeLimitPolicies]', N'U') IS NULL
                BEGIN
                    CREATE TABLE [AgentRuntimeLimitPolicies] (
                        [Id] uniqueidentifier NOT NULL,
                        [ScopeKey] nvarchar(180) NOT NULL,
                        [Scope] nvarchar(16) NOT NULL,
                        [AgentDeviceId] uniqueidentifier NULL,
                        [ClientKey] nvarchar(48) NULL,
                        [MaxConcurrentRequests] int NULL,
                        [MaxPendingRequests] int NULL,
                        [RequestsPerMinute] int NULL,
                        [MaxShellSessions] int NULL,
                        [MaxConcurrentRequestsPerClient] int NULL,
                        [MaxPendingRequestsPerClient] int NULL,
                        [RequestsPerMinutePerClient] int NULL,
                        [MaxShellSessionsPerClient] int NULL,
                        [UpdatedAt] datetimeoffset NOT NULL,
                        [UpdatedByUserId] uniqueidentifier NULL,
                        CONSTRAINT [PK_AgentRuntimeLimitPolicies] PRIMARY KEY ([Id])
                    );
                END;

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE [name] = N'IX_AgentRuntimeLimitPolicies_ScopeKey'
                      AND [object_id] = OBJECT_ID(N'[AgentRuntimeLimitPolicies]')
                )
                    CREATE UNIQUE INDEX [IX_AgentRuntimeLimitPolicies_ScopeKey]
                        ON [AgentRuntimeLimitPolicies] ([ScopeKey]);

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE [name] = N'IX_AgentRuntimeLimitPolicies_AgentDeviceId'
                      AND [object_id] = OBJECT_ID(N'[AgentRuntimeLimitPolicies]')
                )
                    CREATE INDEX [IX_AgentRuntimeLimitPolicies_AgentDeviceId]
                        ON [AgentRuntimeLimitPolicies] ([AgentDeviceId]);
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'ShellIdleTimeoutSeconds') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [ShellIdleTimeoutSeconds] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'ShellMaxLifetimeSeconds') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [ShellMaxLifetimeSeconds] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'ShellMaxOutputChars') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [ShellMaxOutputChars] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'ShellMaxInputChars') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [ShellMaxInputChars] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'InteractiveLeaseIdleSeconds') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [InteractiveLeaseIdleSeconds] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'MaxMcpRequestBytes') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [MaxMcpRequestBytes] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'RelayRequestTimeoutSeconds') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [RelayRequestTimeoutSeconds] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'AgentReconnectGraceSeconds') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [AgentReconnectGraceSeconds] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'MaxCodeModeExecutions') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [MaxCodeModeExecutions] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'MaxCodeModeParallelCalls') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [MaxCodeModeParallelCalls] int NULL;
                IF COL_LENGTH(N'AgentRuntimeLimitPolicies', N'CodeModeTimeoutSeconds') IS NULL
                    ALTER TABLE [AgentRuntimeLimitPolicies] ADD [CodeModeTimeoutSeconds] int NULL;
                IF OBJECT_ID(N'[AgentRuntimeClients]', N'U') IS NULL
                BEGIN
                    CREATE TABLE [AgentRuntimeClients] (
                        [Id] uniqueidentifier NOT NULL,
                        [AgentDeviceId] uniqueidentifier NOT NULL,
                        [ClientKey] nvarchar(48) NOT NULL,
                        [ClientName] nvarchar(80) NOT NULL,
                        [FirstSeenAt] datetimeoffset NOT NULL,
                        [LastSeenAt] datetimeoffset NOT NULL,
                        CONSTRAINT [PK_AgentRuntimeClients] PRIMARY KEY ([Id])
                    );
                END;

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE [name] = N'IX_AgentRuntimeClients_AgentDeviceId_ClientKey'
                      AND [object_id] = OBJECT_ID(N'[AgentRuntimeClients]')
                )
                    CREATE UNIQUE INDEX [IX_AgentRuntimeClients_AgentDeviceId_ClientKey]
                        ON [AgentRuntimeClients] ([AgentDeviceId], [ClientKey]);
                """,
                cancellationToken);
            return;
        }

        throw new InvalidOperationException("Unsupported database provider for schema upgrade.");
    }
}
