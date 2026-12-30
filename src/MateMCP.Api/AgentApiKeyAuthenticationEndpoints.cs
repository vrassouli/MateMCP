using MateMCP.Api.Data;
using MateMCP.Api.Security;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace MateMCP.Api;

public static class AgentApiKeyAuthenticationEndpoints
{
    private static readonly TimeSpan LastUsedUpdateInterval = TimeSpan.FromSeconds(30);

    public static void Map(WebApplication app, string internalKey)
    {
        app.MapPost("/internal/agents/api-key/authenticate", async (
            HttpContext context,
            AgentApiKeyAuthenticationRequest request,
            ControlPlaneDbContext db) =>
        {
            if (!SecretEquals(context.Request.Headers["X-MateMCP-Internal-Key"].ToString(), internalKey))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(request.AgentId) ||
                !AgentApiKeyCredential.TryGetKeyId(request.ApiKey, out var keyId))
                return Results.Unauthorized();

            var apiKey = await db.AgentApiKeys
                .Include(x => x.AgentDevice)
                    .ThenInclude(x => x!.Owner)
                .SingleOrDefaultAsync(
                    x => x.KeyId == keyId &&
                         x.AgentDevice != null &&
                         x.AgentDevice.PublicId == request.AgentId &&
                         x.RevokedAt == null &&
                         !x.AgentDevice.IsRevoked &&
                         x.AgentDevice.Owner != null &&
                         !x.AgentDevice.Owner.IsDisabled,
                    context.RequestAborted);

            if (apiKey?.AgentDevice?.Owner is null ||
                !AgentApiKeyCredential.Verify(request.ApiKey, apiKey.KeyHash))
                return Results.Unauthorized();

            // Avoid a write transaction on every MCP request while keeping the usage timestamp fresh.
            var now = DateTimeOffset.UtcNow;
            if (apiKey.LastUsedAt is null || now - apiKey.LastUsedAt.Value >= LastUsedUpdateInterval)
            {
                apiKey.LastUsedAt = now;
                await db.SaveChangesAsync(context.RequestAborted);
            }

            var scopes = apiKey.AgentDevice.AllowedScopes
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            return Results.Ok(new AgentApiKeyAuthenticationResult(
                apiKey.AgentDevice.PublicId,
                apiKey.AgentDevice.OwnerId.ToString(),
                scopes,
                apiKey.KeyId));
        });
    }

    private static bool SecretEquals(string supplied, string expected)
    {
        var left = Encoding.UTF8.GetBytes(supplied);
        var right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}

public sealed record AgentApiKeyAuthenticationRequest(string AgentId, string ApiKey);
public sealed record AgentApiKeyAuthenticationResult(string AgentId, string OwnerId, string[] Scopes, string? KeyId = null);
