using System.Net;
using System.Net.Http.Json;
using MateMCP.Relay;
using Microsoft.AspNetCore.Http;
using OpenIddict.Abstractions;

public sealed class RelayApiKeyAuthenticatorTests
{
    private const string ApiKeyId = "0123456789abcdef0123456789abcdef";
    private const string ApiKey = "mmcp_0123456789abcdef0123456789abcdef.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public async Task Query_string_key_authenticates_the_requested_device_without_oauth()
    {
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.DoesNotContain(ApiKey, request.RequestUri?.ToString() ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal("internal/agents/api-key/authenticate", request.RequestUri?.PathAndQuery.TrimStart('/'));
            Assert.Equal("internal-key", request.Headers.GetValues("X-MateMCP-Internal-Key").Single());
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains(ApiKey, body, StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new RelayApiKeyAuthenticationResult(
                    "agt_target", "owner-123", ["mcp:read", "mcp:write"], ApiKeyId))
            };
        });
        var context = SecureRequest($"?api_key={Uri.EscapeDataString(ApiKey)}");

        var result = await RelayApiKeyAuthenticator.AuthenticateAsync(
            context,
            "agt_target",
            new StubClientFactory(handler),
            new RelayOptions { InternalApiKey = "internal-key" },
            CancellationToken.None);

        Assert.Equal(RelayApiKeyAuthenticationStatus.Authenticated, result.Status);
        var principal = Assert.IsType<System.Security.Claims.ClaimsPrincipal>(result.Principal);
        Assert.Equal("agt_target", principal.FindFirst("agent_id")?.Value);
        Assert.Equal(RelayApiKeyRequest.ClientDisplayName, principal.FindFirst("matemcp_client_name")?.Value);
        Assert.Equal($"api_key:agt_target:{ApiKeyId}", principal.FindFirst("matemcp_authorization_id")?.Value);
        Assert.True(principal.HasScope("mcp:read"));
        Assert.True(principal.HasScope("mcp:write"));
        Assert.False(principal.HasScope("mcp:shell"));
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Missing_or_malformed_query_key_is_rejected_without_calling_control_plane()
    {
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("Control Plane must not be called."));
        var factory = new StubClientFactory(handler);
        var options = new RelayOptions { InternalApiKey = "internal-key" };

        var missing = await RelayApiKeyAuthenticator.AuthenticateAsync(
            SecureRequest(string.Empty), "agt_target", factory, options, CancellationToken.None);
        Assert.Equal(RelayApiKeyAuthenticationStatus.NotProvided, missing.Status);

        var malformed = await RelayApiKeyAuthenticator.AuthenticateAsync(
            SecureRequest("?api_key=one&api_key=two"), "agt_target", factory, options, CancellationToken.None);
        Assert.Equal(RelayApiKeyAuthenticationStatus.Unauthorized, malformed.Status);
        Assert.Equal("invalid_api_key_parameter", malformed.FailureReason);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Invalid_or_revoked_key_is_rejected_by_control_plane_without_principal()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var invalidKeyContext = SecureRequest($"?api_key={Uri.EscapeDataString(ApiKey)}");
        invalidKeyContext.Request.Headers.Authorization = "Bearer oauth-token";
        var result = await RelayApiKeyAuthenticator.AuthenticateAsync(
            invalidKeyContext,
            "agt_target",
            new StubClientFactory(handler),
            new RelayOptions { InternalApiKey = "internal-key" },
            CancellationToken.None);

        Assert.Equal(RelayApiKeyAuthenticationStatus.Unauthorized, result.Status);
        Assert.Equal("invalid_api_key", result.FailureReason);
        Assert.Null(result.Principal);
    }

    [Fact]
    public async Task Api_key_requires_https_and_is_bound_to_the_requested_device()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new RelayApiKeyAuthenticationResult("agt_other", "owner-123", ["mcp:read"], ApiKeyId))
        }));
        var factory = new StubClientFactory(handler);
        var options = new RelayOptions { InternalApiKey = "internal-key" };

        var insecure = await RelayApiKeyAuthenticator.AuthenticateAsync(
            new DefaultHttpContext { Request = { Scheme = "http", QueryString = new QueryString($"?api_key={ApiKey}") } },
            "agt_target", factory, options, CancellationToken.None);
        Assert.Equal(RelayApiKeyAuthenticationStatus.HttpsRequired, insecure.Status);
        Assert.Equal(0, handler.CallCount);

        var wrongDevice = await RelayApiKeyAuthenticator.AuthenticateAsync(
            SecureRequest($"?api_key={ApiKey}"), "agt_target", factory, options, CancellationToken.None);
        Assert.Equal(RelayApiKeyAuthenticationStatus.Unauthorized, wrongDevice.Status);
        Assert.Equal("invalid_api_key", wrongDevice.FailureReason);
        Assert.Null(wrongDevice.Principal);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Stable_endpoint_rejects_api_keys_but_device_endpoint_prefers_api_key_over_bearer_header()
    {
        var handler = new StubHandler(async (request, cancellationToken) =>
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains(ApiKey, body, StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new RelayApiKeyAuthenticationResult(
                    "agt_target", "owner-123", ["mcp:read"], ApiKeyId))
            };
        });
        var factory = new StubClientFactory(handler);
        var options = new RelayOptions { InternalApiKey = "internal-key" };

        var stable = await RelayApiKeyAuthenticator.AuthenticateAsync(
            SecureRequest($"?api_key={ApiKey}"), null, factory, options, CancellationToken.None);
        Assert.Equal(RelayApiKeyAuthenticationStatus.Unauthorized, stable.Status);
        Assert.Equal("api_key_requires_device_endpoint", stable.FailureReason);
        Assert.Equal(0, handler.CallCount);

        var mixedContext = SecureRequest($"?api_key={ApiKey}");
        mixedContext.Request.Headers.Authorization = "Bearer oauth-token";
        var mixed = await RelayApiKeyAuthenticator.AuthenticateAsync(
            mixedContext, "agt_target", factory, options, CancellationToken.None);
        Assert.Equal(RelayApiKeyAuthenticationStatus.Authenticated, mixed.Status);
        Assert.Equal("agt_target", mixed.Principal?.FindFirst("agent_id")?.Value);
        Assert.True(mixed.Principal?.HasScope("mcp:read"));
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Control_plane_failure_is_non_revealing_and_does_not_expose_the_key()
    {
        var handler = new StubHandler((_, _) => throw new HttpRequestException("network unavailable"));
        var result = await RelayApiKeyAuthenticator.AuthenticateAsync(
            SecureRequest($"?api_key={ApiKey}"),
            "agt_target",
            new StubClientFactory(handler),
            new RelayOptions { InternalApiKey = "internal-key" },
            CancellationToken.None);

        Assert.Equal(RelayApiKeyAuthenticationStatus.ServiceUnavailable, result.Status);
        Assert.Equal("control_plane_unavailable", result.FailureReason);
        Assert.DoesNotContain(ApiKey, result.ToString(), StringComparison.Ordinal);
    }

    private static DefaultHttpContext SecureRequest(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.QueryString = new QueryString(query);
        return context;
    }

    private sealed class StubClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => new(handler, disposeHandler: false) { BaseAddress = new Uri("https://api.test/") };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return send(request, cancellationToken);
        }
    }
}
