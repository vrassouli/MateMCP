using System.Security.Claims;
using MateMCP.Relay;
using Microsoft.AspNetCore.Http;
using OpenIddict.Abstractions;

public sealed class RelayApiKeyRequestTests
{
    [Fact]
    public void Relay_requires_secure_proxy_transport_rate_limits_api_keys_and_redacts_proxy_access_logs()
    {
        var root = FindRepositoryRoot();
        var relayProgram = File.ReadAllText(Path.Combine(root, "src", "MateMCP.Relay", "Program.cs"));
        var forwardedHeadersConfiguration = File.ReadAllText(Path.Combine(root, "src", "MateMCP.Relay", "RelayForwardedHeadersConfiguration.cs"));
        var nginx = File.ReadAllText(Path.Combine(root, "deploy", "relay", "nginx.example.conf"));
        var apiKeyAuthenticator = File.ReadAllText(Path.Combine(root, "src", "MateMCP.Relay", "RelayApiKeyAuthenticator.cs"));

        Assert.Contains("app.UseForwardedHeaders();", relayProgram, StringComparison.Ordinal);
        Assert.Contains("forwarded.KnownProxies.Add(parsed)", forwardedHeadersConfiguration, StringComparison.Ordinal);
        Assert.Contains("!context.Request.IsHttps", apiKeyAuthenticator, StringComparison.Ordinal);
        Assert.Contains("TokenLimit = 300", relayProgram, StringComparison.Ordinal);
        Assert.Contains("Referrer-Policy", relayProgram, StringComparison.Ordinal);
        Assert.Contains("context.Response.Headers.CacheControl = \"no-store\"", relayProgram, StringComparison.Ordinal);
        Assert.Contains("RelayApiKeyAuthenticator.AuthenticateAsync", relayProgram, StringComparison.Ordinal);
        Assert.Contains("app.MapMethods(\"/mcp/{deviceId?}/{authMode?}\"", relayProgram, StringComparison.Ordinal);
        Assert.Contains("string.Equals(authMode, \"api-key\"", relayProgram, StringComparison.Ordinal);
        Assert.Contains("if (!useApiKeyAuthentication)", relayProgram, StringComparison.Ordinal);
        Assert.Contains("RelayApiKeyRequest.RemoveApiKey(context.Request.Query)", relayProgram, StringComparison.Ordinal);
        Assert.Contains("SessionId = RelayRequest.ResolveSessionId(headers, clientIdentity.HasVerifiedGrant)", relayProgram, StringComparison.Ordinal);
        Assert.Contains("HasVerifiedGrant = clientIdentity.HasVerifiedGrant", relayProgram, StringComparison.Ordinal);
        Assert.DoesNotContain("!apiKeyAuthenticated && clientIdentity.HasVerifiedGrant", relayProgram, StringComparison.Ordinal);
        Assert.Contains("$request_method $uri $server_protocol", nginx, StringComparison.Ordinal);
        Assert.DoesNotContain("$request_uri", nginx, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$args", nginx, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$request ", nginx, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Relay_suppresses_framework_request_logs_that_include_full_urls()
    {
        var root = FindRepositoryRoot();
        var relayProgram = File.ReadAllText(Path.Combine(root, "src", "MateMCP.Relay", "Program.cs"));

        Assert.Contains("RelayLoggingConfiguration.Configure(builder.Logging)", relayProgram, StringComparison.Ordinal);
    }
    [Fact]
    public void OAuth_protected_resource_metadata_is_not_advertised_for_the_origin_root()
    {
        var root = FindRepositoryRoot();
        var relayProgram = File.ReadAllText(Path.Combine(root, "src", "MateMCP.Relay", "Program.cs"));

        Assert.DoesNotContain("app.MapGet(\"/.well-known/oauth-protected-resource\"", relayProgram, StringComparison.Ordinal);
        Assert.Contains("app.MapGet(\"/.well-known/oauth-protected-resource/mcp\"", relayProgram, StringComparison.Ordinal);
        Assert.Contains("app.MapGet(\"/.well-known/oauth-protected-resource/mcp/{deviceId}\"", relayProgram, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "global.json")))
            current = current.Parent;
        return current?.FullName ?? throw new DirectoryNotFoundException("Could not find repository root.");
    }
    [Fact]
    public void Api_key_query_parameter_is_read_only_when_exactly_one_non_empty_value_is_present()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?api_key=mmcp_secret");

        Assert.True(RelayApiKeyRequest.HasApiKey(context.Request));
        Assert.True(RelayApiKeyRequest.TryReadApiKey(context.Request, out var key));
        Assert.Equal("mmcp_secret", key);

        context.Request.QueryString = new QueryString("?api_key=first&api_key=second");
        Assert.False(RelayApiKeyRequest.TryReadApiKey(context.Request, out _));

        context.Request.QueryString = new QueryString("?api_key=");
        Assert.False(RelayApiKeyRequest.TryReadApiKey(context.Request, out _));

        context.Request.QueryString = new QueryString("?API_KEY=mmcp_secret");
        Assert.True(RelayApiKeyRequest.TryReadApiKey(context.Request, out key));
        Assert.Equal("mmcp_secret", key);
    }

    [Fact]
    public void Api_key_is_removed_from_the_forwarded_query_without_losing_other_parameters()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?api_key=mmcp_secret&session=abc&filter=one&filter=two&API_KEY=duplicate");

        var forwarded = RelayApiKeyRequest.RemoveApiKey(context.Request.Query);

        Assert.Equal("?session=abc&filter=one&filter=two", forwarded.Value);
        Assert.DoesNotContain("mmcp_secret", forwarded.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("api_key", forwarded.Value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Api_key_principal_is_device_bound_and_contains_only_the_granted_scopes()
    {
        var principal = RelayApiKeyRequest.CreatePrincipal(new RelayApiKeyAuthenticationResult(
            "agt_device_1",
            "owner-123",
            ["mcp:read", "mcp:write"],
            "0123456789abcdef0123456789abcdef"));

        Assert.True(principal.Identity?.IsAuthenticated);
        Assert.Equal("MateMCP.ApiKey", principal.Identity?.AuthenticationType);
        Assert.Equal("owner-123", principal.FindFirstValue(OpenIddictConstants.Claims.Subject));
        Assert.Equal("agt_device_1", principal.FindFirstValue("agent_id"));
        Assert.Equal(RelayApiKeyRequest.ClientId, principal.FindFirstValue("matemcp_client_id"));
        Assert.Equal(RelayApiKeyRequest.ClientDisplayName, principal.FindFirstValue("matemcp_client_name"));
        Assert.Equal("api_key:agt_device_1:0123456789abcdef0123456789abcdef", principal.FindFirstValue("matemcp_authorization_id"));
        Assert.True(principal.HasScope("mcp:read"));
        Assert.True(principal.HasScope("mcp:write"));
        Assert.False(principal.HasScope("mcp:shell"));

        var legacyPrincipal = RelayApiKeyRequest.CreatePrincipal(new RelayApiKeyAuthenticationResult(
            "agt_device_1",
            "owner-123",
            ["mcp:read"]));
        Assert.Null(legacyPrincipal.FindFirstValue("matemcp_authorization_id"));
    }
}
