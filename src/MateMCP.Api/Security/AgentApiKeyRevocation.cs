using MateMCP.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MateMCP.Api.Security;

public static class AgentApiKeyRevocation
{
    public static async Task RevokeForDeviceAsync(
        ControlPlaneDbContext db,
        AgentDevice device,
        Guid userId,
        string actor,
        CancellationToken cancellationToken)
    {
        var apiKey = await db.AgentApiKeys.SingleOrDefaultAsync(
            x => x.AgentDeviceId == device.Id,
            cancellationToken);
        if (apiKey is null || apiKey.RevokedAt is not null)
            return;

        apiKey.RevokedAt = DateTimeOffset.UtcNow;
        apiKey.ProtectedKey = null;
        db.AuditEvents.Add(new AuditEvent
        {
            UserId = userId,
            AgentDeviceId = device.Id,
            EventType = "agent.api_key.revoked",
            Detail = $"keyId={apiKey.KeyId}; reason=device_revoked; actor={actor}"
        });
    }
}
