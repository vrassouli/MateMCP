using System.Security.Claims;
using MateMCP.Relay;

namespace MateMCP.Relay.Tests;

public sealed class McpClientIdentityTests
{
    [Fact]
    public void Identity_is_stable_for_same_oauth_grant()
    {
        var first = McpClientIdentity.FromPrincipal(Principal("chatgpt-client", "grant-1", "ChatGPT"));
        var second = McpClientIdentity.FromPrincipal(Principal("chatgpt-client", "grant-1", "ChatGPT"));

        Assert.Equal(first.ClientKey, second.ClientKey);
        Assert.True(first.HasVerifiedGrant);
        Assert.True(second.HasVerifiedGrant);
        Assert.Equal("ChatGPT", first.ClientName);
    }

    [Fact]
    public void Different_oauth_clients_and_grants_receive_different_keys()
    {
        var chatGpt = McpClientIdentity.FromPrincipal(Principal("chatgpt-client", "grant-1", "ChatGPT"));
        var gemini = McpClientIdentity.FromPrincipal(Principal("gemini-client", "grant-2", "Gemini"));
        var secondChatGptGrant = McpClientIdentity.FromPrincipal(Principal("chatgpt-client", "grant-3", "ChatGPT"));

        Assert.NotEqual(chatGpt.ClientKey, gemini.ClientKey);
        Assert.NotEqual(chatGpt.ClientKey, secondChatGptGrant.ClientKey);
        Assert.StartsWith("mcp_", chatGpt.ClientKey, StringComparison.Ordinal);
        Assert.Equal(36, chatGpt.ClientKey.Length);
    }

    [Fact]
    public void Client_supplied_internal_context_headers_are_reserved()
    {
        Assert.True(McpClientIdentity.IsReservedHeader("X-MateMCP-Client-Key"));
        Assert.True(McpClientIdentity.IsReservedHeader("X-MateMCP-Verified-Grant"));
        Assert.True(McpClientIdentity.IsReservedHeader("X-MateMCP-Context-Signature"));
    }

    [Fact]
    public void Api_key_with_verified_key_id_has_stable_grant_identity_that_rotates_on_renewal()
    {
        var first = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agt_1", "owner", ["mcp:read"], "key-1")));
        var repeat = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agt_1", "owner", ["mcp:read"], "key-1")));
        var renewed = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agt_1", "owner", ["mcp:read"], "key-2")));
        var otherDevice = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agt_2", "owner", ["mcp:read"], "key-1")));
        var oauth = McpClientIdentity.FromPrincipal(Principal("chatgpt-client", "grant-1", "ChatGPT"));

        Assert.True(first.HasVerifiedGrant);
        Assert.Equal(RelayApiKeyRequest.ClientDisplayName, first.ClientName);
        Assert.StartsWith("mcp_", first.ClientKey, StringComparison.Ordinal);
        Assert.Equal(36, first.ClientKey.Length);
        Assert.Equal(first.ClientKey, repeat.ClientKey);
        Assert.NotEqual(first.ClientKey, renewed.ClientKey);
        Assert.NotEqual(first.ClientKey, otherDevice.ClientKey);
        Assert.NotEqual(first.ClientKey, oauth.ClientKey);
    }

    [Fact]
    public void Legacy_api_key_without_key_id_and_legacy_oauth_principals_do_not_have_verified_grant_identity()
    {
        var apiKeyWithoutId = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agent", "owner", ["mcp"])));
        var legacy = McpClientIdentity.FromPrincipal(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "owner"), new Claim("client_id", "client")], "Bearer")));

        Assert.False(apiKeyWithoutId.HasVerifiedGrant);
        Assert.Equal(RelayApiKeyRequest.ClientDisplayName, apiKeyWithoutId.ClientName);
        Assert.False(legacy.HasVerifiedGrant);
    }

    private static ClaimsPrincipal Principal(string clientId, string grantId, string clientName)
    {
        var identity = new ClaimsIdentity("Bearer");
        identity.AddClaim(new Claim("matemcp_client_id", clientId));
        identity.AddClaim(new Claim("matemcp_authorization_id", grantId));
        identity.AddClaim(new Claim("matemcp_client_name", clientName));
        return new ClaimsPrincipal(identity);
    }
}
