using System.Data;
using System.Security.Cryptography;
using System.Text;
using MateMCP.Api.Data;
using MateMCP.Api.Security;
using Microsoft.EntityFrameworkCore;

public static class DeviceManagementEndpoints
{
    public static void Map(WebApplication app, string relayUrl)
    {
        app.MapGet("/api/agents/{agentId}/devices", async (string agentId, HttpContext context, ControlPlaneDbContext db) =>
        {
            var actor = await AuthenticateAgent(context, agentId, db);
            if (actor is null) return Results.Unauthorized();

            List<AgentDevice> devices;
            if (db.Database.IsSqlite())
            {
                // EF Core's SQLite provider rejects LINQ ORDER BY over DateTimeOffset.
                // Keep filtering and ordering in the database using the stored UTC value.
                devices = await db.Agents
                    .FromSqlInterpolated($"""
                        SELECT *
                        FROM "Agents"
                        WHERE "OwnerId" = {actor.OwnerId} AND "IsRevoked" = 0
                        ORDER BY "Name", "CreatedAt"
                        """)
                    .AsNoTracking()
                    .ToListAsync(context.RequestAborted);
            }
            else
            {
                devices = await db.Agents
                    .Where(x => x.OwnerId == actor.OwnerId && !x.IsRevoked)
                    .OrderBy(x => x.Name)
                    .ThenBy(x => x.CreatedAt)
                    .AsNoTracking()
                    .ToListAsync(context.RequestAborted);
            }

            var deviceIds = devices.Select(x => x.Id).ToArray();
            var apiKeys = deviceIds.Length == 0
                ? []
                : await db.AgentApiKeys
                    .Where(x => deviceIds.Contains(x.AgentDeviceId))
                    .AsNoTracking()
                    .ToListAsync(context.RequestAborted);
            var apiKeysByDevice = apiKeys.ToDictionary(x => x.AgentDeviceId);
            var onlineAfter = DateTimeOffset.UtcNow.AddMinutes(-2);

            return Results.Ok(devices.Select(device =>
            {
                apiKeysByDevice.TryGetValue(device.Id, out var apiKey);
                return new
                {
                    id = device.PublicId,
                    device.Name,
                    device.Platform,
                    status = device.LastSeenAt > onlineAfter ? "online" : "offline",
                    device.CreatedAt,
                    device.LastSeenAt,
                    device.LastUsedAt,
                    apiKeyStatus = apiKey is null ? "none" : apiKey.RevokedAt is null ? "active" : "revoked",
                    apiKeyId = apiKey?.KeyId,
                    apiKeyRecoverable = apiKey is { RevokedAt: null, ProtectedKey: not null },
                    apiKeyCreatedAt = apiKey?.CreatedAt,
                    apiKeyLastUsedAt = apiKey?.LastUsedAt,
                    mcpUrl = $"{relayUrl.TrimEnd('/')}/mcp/{device.PublicId}",
                    isCurrent = string.Equals(device.PublicId, actor.PublicId, StringComparison.Ordinal)
                };
            }));
        });

        app.MapDelete("/api/agents/{agentId}/devices/{targetAgentId}", async (
            string agentId,
            string targetAgentId,
            HttpContext context,
            ControlPlaneDbContext db) =>
        {
            var actor = await AuthenticateAgent(context, agentId, db);
            if (actor is null) return Results.Unauthorized();

            var target = await FindOwnedActiveDeviceAsync(targetAgentId, actor.OwnerId, db, context.RequestAborted);
            if (target is null) return Results.NotFound();

            target.IsRevoked = true;
            await AgentApiKeyRevocation.RevokeForDeviceAsync(db, target, actor.OwnerId, actor.PublicId, context.RequestAborted);
            db.AuditEvents.Add(new AuditEvent
            {
                UserId = actor.OwnerId,
                AgentDeviceId = target.Id,
                EventType = "agent.revoked.by-device",
                Detail = $"{target.Name}; actor={actor.PublicId}"
            });
            await db.SaveChangesAsync(context.RequestAborted);
            return Results.Ok(new { status = "revoked", deviceId = target.PublicId });
        });

        app.MapGet("/api/agents/{agentId}/devices/{targetAgentId}/api-key", async (
            string agentId,
            string targetAgentId,
            HttpContext context,
            ControlPlaneDbContext db,
            AgentApiKeyProtection protection) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Items["MateMCP.ReferrerPolicy"] = "no-referrer";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";

            var actor = await AuthenticateAgent(context, agentId, db);
            if (actor is null) return Results.Unauthorized();
            var target = await FindOwnedActiveDeviceAsync(targetAgentId, actor.OwnerId, db, context.RequestAborted);
            if (target is null) return Results.NotFound();
            if (!Uri.TryCreate(relayUrl, UriKind.Absolute, out var relayUri) || relayUri.Scheme != Uri.UriSchemeHttps)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var key = await db.AgentApiKeys.AsNoTracking().SingleOrDefaultAsync(
                x => x.AgentDeviceId == target.Id && x.RevokedAt == null, context.RequestAborted);
            if (key is null) return Results.NotFound();
            try
            {
                var token = protection.Recover(key);
                if (token is null)
                    return Results.Conflict(new { error = "api_key_not_recoverable" });
                return Results.Ok(new AgentApiKeyIssue(token, key.CreatedAt, key.KeyId));
            }
            catch (CryptographicException)
            {
                // Keep the existing hash usable; never reveal corrupt material or exception contents.
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapPost("/api/agents/{agentId}/devices/{targetAgentId}/api-key", async (
            string agentId,
            string targetAgentId,
            HttpContext context,
            ControlPlaneDbContext db) =>
            await IssueApiKeyAsync(agentId, targetAgentId, context, db, relayUrl, renew: false));

        app.MapPost("/api/agents/{agentId}/devices/{targetAgentId}/api-key/renew", async (
            string agentId,
            string targetAgentId,
            HttpContext context,
            ControlPlaneDbContext db) =>
            await IssueApiKeyAsync(agentId, targetAgentId, context, db, relayUrl, renew: true));

        app.MapPost("/api/agents/{agentId}/devices/{targetAgentId}/api-key/revoke", async (
            string agentId,
            string targetAgentId,
            HttpContext context,
            ControlPlaneDbContext db) =>
            await RevokeApiKeyAsync(agentId, targetAgentId, context, db));

        app.MapDelete("/api/agents/{agentId}/devices/{targetAgentId}/api-key", async (
            string agentId,
            string targetAgentId,
            HttpContext context,
            ControlPlaneDbContext db) =>
            await DeleteApiKeyAsync(agentId, targetAgentId, context, db));
    }

    private static async Task<IResult> IssueApiKeyAsync(
        string agentId,
        string targetAgentId,
        HttpContext context,
        ControlPlaneDbContext db,
        string relayUrl,
        bool renew)
    {
        if (!Uri.TryCreate(relayUrl, UriKind.Absolute, out var relayUri) || relayUri.Scheme != Uri.UriSchemeHttps)
            return Results.Problem("Device API-key links require an HTTPS Relay public URL.", statusCode: StatusCodes.Status503ServiceUnavailable);

        var actor = await AuthenticateAgent(context, agentId, db);
        if (actor is null) return Results.Unauthorized();

        var target = await FindOwnedActiveDeviceAsync(targetAgentId, actor.OwnerId, db, context.RequestAborted);
        if (target is null) return Results.NotFound();

        context.Response.Headers.CacheControl = "no-store";
        context.Items["MateMCP.ReferrerPolicy"] = "no-referrer";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
        var existing = await db.AgentApiKeys.SingleOrDefaultAsync(
            x => x.AgentDeviceId == target.Id,
            context.RequestAborted);

        if (!renew && existing is { RevokedAt: null })
            return Results.Conflict(new { error = "api_key_already_active", message = "An API key is already active for this device. Renew it to replace the current key." });

        var generated = AgentApiKeyCredential.Generate();
        var protectedKey = context.RequestServices.GetRequiredService<AgentApiKeyProtection>().Protect(target.Id, generated);
        var now = DateTimeOffset.UtcNow;
        var previousKeyId = existing?.KeyId;

        if (existing is null)
        {
            db.AgentApiKeys.Add(new AgentApiKey
            {
                AgentDeviceId = target.Id,
                KeyId = generated.KeyId,
                KeyHash = generated.KeyHash,
                ProtectedKey = protectedKey,
                CreatedAt = now
            });
        }
        else
        {
            existing.KeyId = generated.KeyId;
            existing.KeyHash = generated.KeyHash;
            existing.ProtectedKey = protectedKey;
            existing.CreatedAt = now;
            existing.LastUsedAt = null;
            existing.RevokedAt = null;
        }

        db.AuditEvents.Add(new AuditEvent
        {
            UserId = actor.OwnerId,
            AgentDeviceId = target.Id,
            EventType = renew ? "agent.api_key.renewed" : "agent.api_key.created",
            Detail = $"keyId={generated.KeyId}; previousKeyId={previousKeyId ?? "none"}; actor={actor.PublicId}"
        });

        try
        {
            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            return Results.Ok(new AgentApiKeyIssue(generated.Token, now, generated.KeyId));
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(context.RequestAborted);
            return Results.Conflict(new { error = "api_key_conflict", message = "The API key changed concurrently. Refresh the device list and retry." });
        }
    }

    private static async Task<IResult> RevokeApiKeyAsync(
        string agentId,
        string targetAgentId,
        HttpContext context,
        ControlPlaneDbContext db)
    {
        var actor = await AuthenticateAgent(context, agentId, db);
        if (actor is null) return Results.Unauthorized();

        var target = await FindOwnedActiveDeviceAsync(targetAgentId, actor.OwnerId, db, context.RequestAborted);
        if (target is null) return Results.NotFound();

        var apiKey = await db.AgentApiKeys.SingleOrDefaultAsync(
            x => x.AgentDeviceId == target.Id,
            context.RequestAborted);
        if (apiKey is null || apiKey.RevokedAt is not null)
            return Results.Ok(new { status = "revoked" });

        apiKey.RevokedAt = DateTimeOffset.UtcNow;
        apiKey.ProtectedKey = null;
        db.AuditEvents.Add(new AuditEvent
        {
            UserId = actor.OwnerId,
            AgentDeviceId = target.Id,
            EventType = "agent.api_key.revoked",
            Detail = $"keyId={apiKey.KeyId}; actor={actor.PublicId}"
        });
        await db.SaveChangesAsync(context.RequestAborted);
        return Results.Ok(new { status = "revoked" });
    }

    private static async Task<IResult> DeleteApiKeyAsync(
        string agentId,
        string targetAgentId,
        HttpContext context,
        ControlPlaneDbContext db)
    {
        var actor = await AuthenticateAgent(context, agentId, db);
        if (actor is null) return Results.Unauthorized();

        var target = await FindOwnedActiveDeviceAsync(targetAgentId, actor.OwnerId, db, context.RequestAborted);
        if (target is null) return Results.NotFound();

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
        var apiKey = await db.AgentApiKeys.SingleOrDefaultAsync(
            x => x.AgentDeviceId == target.Id,
            context.RequestAborted);
        if (apiKey is null)
        {
            await transaction.CommitAsync(context.RequestAborted);
            return Results.Ok(new { status = "deleted" });
        }

        var keyId = apiKey.KeyId;
        apiKey.RevokedAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(context.RequestAborted);
        db.AgentApiKeys.Remove(apiKey);
        db.AuditEvents.Add(new AuditEvent
        {
            UserId = actor.OwnerId,
            AgentDeviceId = target.Id,
            EventType = "agent.api_key.deleted",
            Detail = $"keyId={keyId}; actor={actor.PublicId}"
        });
        await db.SaveChangesAsync(context.RequestAborted);
        await transaction.CommitAsync(context.RequestAborted);
        return Results.Ok(new { status = "deleted" });
    }

    private static Task<AgentDevice?> FindOwnedActiveDeviceAsync(
        string targetAgentId,
        Guid ownerId,
        ControlPlaneDbContext db,
        CancellationToken cancellationToken)
        => db.Agents.SingleOrDefaultAsync(
            x => x.PublicId == targetAgentId && x.OwnerId == ownerId && !x.IsRevoked,
            cancellationToken);

    private static async Task<AgentDevice?> AuthenticateAgent(HttpContext context, string id, ControlPlaneDbContext db)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var credentialHash = Hash(authorization[7..]);
        return await db.Agents
            .Include(x => x.Owner)
            .SingleOrDefaultAsync(
                x => x.PublicId == id &&
                     x.CredentialHash == credentialHash &&
                     !x.IsRevoked &&
                     x.Owner != null &&
                     !x.Owner.IsDisabled,
                context.RequestAborted);
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed record AgentApiKeyIssue(string ApiKey, DateTimeOffset CreatedAt, string KeyId);
