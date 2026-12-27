using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MateMCP.Agent.Context;

namespace MateMCP.Agent.Security;

public sealed class BearerTokenMiddleware(RequestDelegate next, AgentRequestContextAuthenticator requestContextAuthenticator)
{
    public async Task InvokeAsync(HttpContext context, LocalAccessCredential credential)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }

        var expected = credential.Token;
        var authorization = context.Request.Headers.Authorization.ToString();
        var supplied = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(expected) || !FixedEquals(expected, supplied))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // This identity represents the holder of the local Agent access token, not a
        // human account or an administrative role. The token authenticates this local
        // MCP client to the Agent; it must never imply API/Relay user roles.
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "local-mcp-client"),
            new Claim(ClaimTypes.Name, "MateMCP local MCP client")
        ], authenticationType: "MateMCP.LocalBearer"));

        AgentRequestContext requestContext;
        if (AgentRequestContextAuthenticator.HasContextHeaders(context.Request.Headers))
        {
            if (!requestContextAuthenticator.TryRead(context.Request.Headers, out requestContext))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }
        else
        {
            requestContext = AgentRequestContext.Local(context);
        }

        context.Items[AgentRequestContext.ItemKey] = requestContext;
        using var ambientScope = AgentRequestContextAccessor.PushAmbient(requestContext);        await next(context);
    }

    private static bool FixedEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
