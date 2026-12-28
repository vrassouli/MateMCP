using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace MateMCP.Agent.Context;

public sealed record AgentRequestContext(
    string ClientKey,
    string ClientName,
    string SessionId,
    string RequestId,
    string OperationId,
    bool IsRelayed,
    bool HasVerifiedGrant = false)
{
    public const string ItemKey = "MateMCP.AgentRequestContext";
    private const string StatelessRelaySessionPrefix = "relay-stateless-";

    // Relay-generated IDs correlate transport requests, not a persistent AI conversation.
    // Only an authenticated grant can own resources across such IDs. Explicit client
    // sessions, local clients and legacy Relay requests retain their session boundary.
    // Never use this property for approval rules or operation deduplication.
    public string? ResourceSessionId =>
        IsRelayed && HasVerifiedGrant && ClientKey.StartsWith("mcp_", StringComparison.Ordinal) &&
        SessionId.StartsWith(StatelessRelaySessionPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(SessionId[StatelessRelaySessionPrefix.Length..], "N", out _)
            ? null
            : SessionId;

    public static AgentRequestContext Local(HttpContext? context)
    {
        var session = context?.Request.Headers["Mcp-Session-Id"].ToString();
        if (string.IsNullOrWhiteSpace(session))
            session = "local-session";
        else
            session = NormalizeSession(session);

        var requestId = context?.TraceIdentifier;
        if (string.IsNullOrWhiteSpace(requestId))
            requestId = Guid.NewGuid().ToString("N");

        var operationId = context?.Request.Headers["X-MateMCP-Operation-Id"].ToString();
        if (string.IsNullOrWhiteSpace(operationId))
            operationId = requestId;

        return new AgentRequestContext("local", "Local MCP client", session, requestId, operationId, false);
    }

    internal static string NormalizeSession(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length is > 0 and <= 128 &&
            trimmed.All(ch => ch is >= (char)0x21 and <= (char)0x7e))
            return trimmed;

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed))).ToLowerInvariant();
    }
}

public sealed class AgentRequestContextAccessor(IHttpContextAccessor httpContextAccessor)
{
    private static readonly AsyncLocal<AgentRequestContext?> AmbientContext = new();
    public static AgentRequestContext? Ambient => AmbientContext.Value;

    public static IDisposable PushAmbient(AgentRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = AmbientContext.Value;
        AmbientContext.Value = context;
        return new AmbientScope(previous);
    }

    private sealed class AmbientScope(AgentRequestContext? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            AmbientContext.Value = previous;
            _disposed = true;
        }
    }

    public AgentRequestContext? Current
    {
        get
        {
            var context = httpContextAccessor.HttpContext;
            return context?.Items.TryGetValue(AgentRequestContext.ItemKey, out var value) == true &&
                   value is AgentRequestContext requestContext
                ? requestContext
                : context is null ? Ambient : AgentRequestContext.Local(context);
        }
    }
}
