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
