using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OpenIddict.Abstractions;

namespace MateMCP.Relay;

public sealed record RelayApiKeyAuthenticationResult(string AgentId, string OwnerId, string[] Scopes, string? KeyId = null);

public static class RelayApiKeyRequest
{
    public const string QueryParameterName = "api_key";
    public const string ClientId = "api_key";
    public const string ClientDisplayName = "API key client";

    public static bool HasApiKey(HttpRequest request)
        => request.Query.Keys.Any(key => string.Equals(key, QueryParameterName, StringComparison.OrdinalIgnoreCase));

    public static bool TryReadApiKey(HttpRequest request, out string apiKey)
    {
        apiKey = string.Empty;
        var matches = request.Query
            .Where(item => string.Equals(item.Key, QueryParameterName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1 || matches[0].Value.Count != 1)
            return false;

        var value = matches[0].Value[0];
        if (string.IsNullOrWhiteSpace(value))
            return false;

        apiKey = value;
        return true;
    }

    public static QueryString RemoveApiKey(IQueryCollection query)
    {
        var parameters = query
            .Where(item => !string.Equals(item.Key, QueryParameterName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(item => item.Value.Select(value => new KeyValuePair<string, string?>(item.Key, value)));
        return QueryString.Create(parameters);
    }

    public static ClaimsPrincipal CreatePrincipal(RelayApiKeyAuthenticationResult authentication)
    {
        var identity = new ClaimsIdentity("MateMCP.ApiKey");
        identity.AddClaim(new Claim(OpenIddictConstants.Claims.Subject, authentication.OwnerId));
        identity.AddClaim(new Claim("agent_id", authentication.AgentId));
        identity.AddClaim(new Claim("matemcp_client_id", ClientId));
        identity.AddClaim(new Claim("matemcp_client_name", ClientDisplayName));
        var keyId = authentication.KeyId?.Trim();
        if (!string.IsNullOrWhiteSpace(keyId))
            identity.AddClaim(new Claim("matemcp_authorization_id", $"api_key:{authentication.AgentId}:{keyId}"));
        identity.SetScopes(authentication.Scopes);
        return new ClaimsPrincipal(identity);
    }
}
