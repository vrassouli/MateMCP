using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using OpenIddict.Abstractions;

namespace MateMCP.Relay;

internal sealed record McpClientIdentity(string ClientKey, string ClientName, bool HasVerifiedGrant)
{
    private static readonly string[] ReservedHeaders =
    [
        "X-MateMCP-Client-Key",
        "X-MateMCP-Client-Name",
        "X-MateMCP-Logical-Session",
        "X-MateMCP-Relay-Request",
        "X-MateMCP-Relay-Operation",
        "X-MateMCP-Verified-Grant",
        "X-MateMCP-Context-Signature"
    ];

    public static McpClientIdentity FromPrincipal(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var clientId = FirstNonEmpty(
            principal.FindFirstValue("matemcp_client_id"),
            principal.FindFirstValue(OpenIddictConstants.Claims.ClientId),
            principal.FindFirstValue("client_id"),
            principal.FindFirstValue("azp"));
        var grantId = FirstNonEmpty(
            principal.FindFirstValue("matemcp_authorization_id"),
            principal.FindFirstValue("oi_au_id"));
        var subject = principal.FindFirstValue(OpenIddictConstants.Claims.Subject);

        var stableIdentity = string.Join('\n',
            clientId ?? "unknown-client",
            grantId ?? subject ?? "legacy-grant");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableIdentity)))
            .ToLowerInvariant();
        var key = "mcp_" + digest[..32];

        var name = FirstNonEmpty(
            principal.FindFirstValue("matemcp_client_name"),
            principal.FindFirstValue("client_name"),
            clientId) ?? "Unknown MCP client";
        name = new string(name.Where(ch => !char.IsControl(ch)).Take(80).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = "Unknown MCP client";

        return new McpClientIdentity(key, name, grantId is not null);
    }

    public static bool IsReservedHeader(string name)
        => ReservedHeaders.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
