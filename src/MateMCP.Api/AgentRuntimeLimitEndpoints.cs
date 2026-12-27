using System.Security.Cryptography;
using System.Text;
using MateMCP.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MateMCP.Api;

public static class AgentRuntimeLimitEndpoints
{
    private const string PolicyAuditEvent = "admin.runtime_limits.updated";

    public static void Map(WebApplication app, string internalKey)
    {
        app.MapGet("/api/agents/{agentId}/runtime-limits", async (
            string agentId,
            HttpContext context,
            ControlPlaneDbContext db) =>
        {
            var agent = await AuthenticateAgentAsync(context, agentId, db);
            if (agent is null) return Results.Unauthorized();

            var version = await GetVersionAsync(db, context.RequestAborted);
            var policies = await db.AgentRuntimeLimitPolicies.AsNoTracking().ToListAsync(context.RequestAborted);
            if (version != await GetVersionAsync(db, context.RequestAborted))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var snapshot = BuildAgentSnapshot(agent.Id, policies, version);
            return Results.Ok(snapshot);
        });

        app.MapGet("/internal/relay/runtime-limits", async (
            HttpContext context,
            ControlPlaneDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(internalKey) || !SecretEquals(context.Request.Headers["X-MateMCP-Internal-Key"].ToString(), internalKey))
                return Results.Unauthorized();

            var agents = await db.Agents.AsNoTracking()
                .Where(x => !x.IsRevoked && x.Owner != null && !x.Owner.IsDisabled)
                .Select(x => new { x.Id, x.PublicId })
                .ToListAsync(context.RequestAborted);
            var version = await GetVersionAsync(db, context.RequestAborted);
            var policies = await db.AgentRuntimeLimitPolicies.AsNoTracking().ToListAsync(context.RequestAborted);
            if (version != await GetVersionAsync(db, context.RequestAborted))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var defaults = RuntimeLimitPolicyResolver.Resolve(
                policies.SingleOrDefault(x => x.ScopeKey == "system"),
                null,
                [],
                version);
            var snapshots = agents.ToDictionary(
                x => x.PublicId,
                x => BuildAgentSnapshot(x.Id, policies, version),
                StringComparer.Ordinal);
            return Results.Ok(new RelayRuntimeLimitsSnapshot(version, defaults, snapshots));
        });

        app.MapPost("/api/agents/{agentId}/runtime-limits/applied", async (
            string agentId, long version, HttpContext context, ControlPlaneDbContext db) =>
        {
            var agent = await AuthenticateAgentAsync(context, agentId, db);
            if (agent is null) return Results.Unauthorized();
            return await RecordAppliedAsync(db, agent.Id, version, context.RequestAborted);
        });

        app.MapPost("/internal/relay/runtime-limits/applied", async (
            long version, HttpContext context, ControlPlaneDbContext db) =>
        {
            if (string.IsNullOrWhiteSpace(internalKey) || !SecretEquals(context.Request.Headers["X-MateMCP-Internal-Key"].ToString(), internalKey))
                return Results.Unauthorized();
            return await RecordAppliedAsync(db, null, version, context.RequestAborted);
        });
    }

    private static async Task<IResult> RecordAppliedAsync(ControlPlaneDbContext db, Guid? agentId,
        long version, CancellationToken ct)
    {
        var expected = await GetVersionAsync(db, ct);
        if (version < 0 || version > expected) return Results.BadRequest();
        var eventType = agentId.HasValue ? "admin.runtime_limits.agent_applied" : "admin.runtime_limits.relay_applied";
        var detail = version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var latest = await db.AuditEvents.AsNoTracking()
            .Where(x => x.EventType == eventType && x.AgentDeviceId == agentId)
            .OrderByDescending(x => x.Id).Select(x => x.Detail).FirstOrDefaultAsync(ct);
        if (long.TryParse(latest, out var recorded) && recorded >= version) return Results.NoContent();
        db.AuditEvents.Add(new AuditEvent
        {
            AgentDeviceId = agentId, EventType = eventType, Detail = detail,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static AgentRuntimeLimitsSnapshot BuildAgentSnapshot(
        Guid agentId,
        IReadOnlyCollection<AgentRuntimeLimitPolicy> policies,
        long version)
    {
        var agent = policies.SingleOrDefault(x => x.ScopeKey == $"agent:{agentId:N}");
        var clients = policies.Where(x => x.AgentDeviceId == agentId && x.Scope == "client");
        return RuntimeLimitPolicyResolver.Resolve(
            policies.SingleOrDefault(x => x.ScopeKey == "system"),
            agent,
            clients,
            version);
    }

    private static async Task<long> GetVersionAsync(ControlPlaneDbContext db, CancellationToken cancellationToken)
        => await db.AuditEvents.Where(x => x.EventType == PolicyAuditEvent)
            .Select(x => (long?)x.Id)
            .MaxAsync(cancellationToken) ?? 0;

    private static async Task<AgentDevice?> AuthenticateAgentAsync(HttpContext context, string id, ControlPlaneDbContext db)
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

    private static bool SecretEquals(string left, string right)
    {
        var x = Encoding.UTF8.GetBytes(left);
        var y = Encoding.UTF8.GetBytes(right);
        return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
    }
}