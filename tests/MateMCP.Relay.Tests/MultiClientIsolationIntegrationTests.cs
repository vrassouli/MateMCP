using System.Collections.Concurrent;
using System.Security.Claims;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Context;
using MateMCP.Agent.Desktop;
using MateMCP.Agent.Security;
using MateMCP.Agent.Relay;
using AgentRelayRequest = MateMCP.Agent.Relay.RelayRequest;
using AgentRelayResponse = MateMCP.Agent.Relay.RelayResponse;
using MateMCP.Relay;

namespace MateMCP.Relay.Tests;

public sealed class MultiClientIsolationIntegrationTests
{
    [Fact]
    public async Task Two_oauth_clients_keep_signed_context_and_independent_concurrency_through_agent_pipeline()
    {
        var chatGpt = CreateIdentity("chatgpt-client", "chatgpt-grant", "ChatGPT");
        var gemini = CreateIdentity("gemini-client", "gemini-grant", "Gemini");
        Assert.NotEqual(chatGpt.ClientKey, gemini.ClientKey);

        var limits = new AgentRuntimeLimitsProvider();
        Assert.True(limits.Apply(new AgentRuntimeLimitsSnapshot(
            1,
            new RuntimeLimitValues(2, 64, 300, 8),
            new RuntimeLimitValues(1, 32, 120, 4),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal))));

        using var agentLimiter = new AgentRequestConcurrencyLimiter(limits);
        var httpContextAccessor = new HttpContextAccessor();
        var requestContextAccessor = new AgentRequestContextAccessor(httpContextAccessor);
        var authenticator = new AgentRequestContextAuthenticator();
        var credential = new LocalAccessCredential("integration-local-token");

        var chatFirstEntered = NewContextSignal();
        var geminiEntered = NewContextSignal();
        var chatSecondEntered = NewContextSignal();
        var releaseChatFirst = NewSignal();
        var releaseGemini = NewSignal();
        var releaseChatSecond = NewSignal();
        var activeRequests = 0;

        RequestDelegate agentEndpoint = async context =>
        {
            var current = requestContextAccessor.Current
                ?? throw new InvalidOperationException("Agent request context was not established.");

            Interlocked.Increment(ref activeRequests);
            try
            {
                switch (current.RequestId)
                {
                    case "chat-first":
                        chatFirstEntered.TrySetResult(current);
                        await releaseChatFirst.Task;
                        break;
                    case "gemini-first":
                        geminiEntered.TrySetResult(current);
                        await releaseGemini.Task;
                        break;
                    case "chat-second":
                        chatSecondEntered.TrySetResult(current);
                        await releaseChatSecond.Task;
                        break;
                    default:
                        throw new InvalidOperationException($"Unexpected request id '{current.RequestId}'.");
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeRequests);
            }
        };

        var concurrency = new AgentRequestConcurrencyMiddleware(agentEndpoint);
        var bearer = new BearerTokenMiddleware(
            context => concurrency.InvokeAsync(context, requestContextAccessor, agentLimiter),
            authenticator);

        var sentResponses = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        await using var scheduler = new RelayRequestScheduler(
            maxConcurrency: 2,
            forward: async (request, cancellationToken) =>
            {
                var context = CreateAgentContext(request, authenticator);
                httpContextAccessor.HttpContext = context;
                try
                {
                    await bearer.InvokeAsync(context, credential);
                    if (context.Response.StatusCode != StatusCodes.Status200OK)
                        throw new InvalidOperationException($"Agent rejected request '{request.Id}' with HTTP {context.Response.StatusCode}.");
                }
                finally
                {
                    httpContextAccessor.HttpContext = null;
                }

                return new AgentRelayResponse(request.Id, StatusCodes.Status200OK, new(), null, null);
            },
            send: (response, _) =>
            {
                sentResponses.TryAdd(response.Id, 0);
                return Task.CompletedTask;
            },
            connectionToken: CancellationToken.None,
            runtimeLimits: limits);

        try
        {
            Assert.True(scheduler.TryQueue(CreateRelayRequest("chat-first", chatGpt, "chat-session-a")));
            Assert.True(scheduler.TryQueue(CreateRelayRequest("gemini-first", gemini, "gemini-session-b")));

            var firstContexts = await Task.WhenAll(
                chatFirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)),
                geminiEntered.Task.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal(2, Volatile.Read(ref activeRequests));
            Assert.Equal(chatGpt.ClientKey, firstContexts[0].ClientKey);
            Assert.Equal("ChatGPT", firstContexts[0].ClientName);
            Assert.Equal("chat-session-a", firstContexts[0].SessionId);
            Assert.Equal("chat-first", firstContexts[0].RequestId);
            Assert.Equal("operation-chat-first", firstContexts[0].OperationId);
            Assert.True(firstContexts[0].IsRelayed);

            Assert.Equal(gemini.ClientKey, firstContexts[1].ClientKey);
            Assert.Equal("Gemini", firstContexts[1].ClientName);
            Assert.Equal("gemini-session-b", firstContexts[1].SessionId);
            Assert.Equal("gemini-first", firstContexts[1].RequestId);
            Assert.Equal("operation-gemini-first", firstContexts[1].OperationId);
            Assert.True(firstContexts[1].IsRelayed);

            Assert.True(scheduler.TryQueue(CreateRelayRequest("chat-second", chatGpt, "chat-session-c")));
            await Task.Delay(100);
            Assert.False(chatSecondEntered.Task.IsCompleted);
            Assert.Equal(2, Volatile.Read(ref activeRequests));

            releaseChatFirst.TrySetResult();
            var secondContext = await chatSecondEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(chatGpt.ClientKey, secondContext.ClientKey);
            Assert.Equal("chat-session-c", secondContext.SessionId);
            Assert.Equal("chat-second", secondContext.RequestId);
            Assert.Equal(2, Volatile.Read(ref activeRequests));

            releaseGemini.TrySetResult();
            releaseChatSecond.TrySetResult();
            await scheduler.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(0, Volatile.Read(ref activeRequests));
            Assert.Equal(3, sentResponses.Count);
            Assert.Contains("chat-first", sentResponses.Keys);
            Assert.Contains("gemini-first", sentResponses.Keys);
            Assert.Contains("chat-second", sentResponses.Keys);
        }
        finally
        {
            releaseChatFirst.TrySetResult();
            releaseGemini.TrySetResult();
            releaseChatSecond.TrySetResult();
            await scheduler.DrainAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Stateless_relay_requests_preserve_grant_resource_scope_through_signed_agent_context()
    {
        var chatGpt = CreateIdentity("chatgpt-client", "chatgpt-grant", "ChatGPT");
        var gemini = CreateIdentity("gemini-client", "gemini-grant", "Gemini");
        var otherChatGptGrant = CreateIdentity("chatgpt-client", "another-grant", "ChatGPT");
        var authenticator = new AgentRequestContextAuthenticator();
        var credential = new LocalAccessCredential("integration-local-token");

        async Task<AgentRequestContext> Forward(string requestId, McpClientIdentity identity, string? session = null)
        {
            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            if (session is not null)
                headers["Mcp-Session-Id"] = [session];

            var relayRequest = new global::MateMCP.Relay.RelayRequest(
                requestId, "POST", "/mcp", headers, null, $"operation-{requestId}",
                identity.ClientKey, identity.ClientName)
            {
                SessionId = global::MateMCP.Relay.RelayRequest.ResolveSessionId(headers, identity.HasVerifiedGrant),
                HasVerifiedGrant = identity.HasVerifiedGrant
            };
            var agentRequest = System.Text.Json.JsonSerializer.Deserialize<AgentRelayRequest>(
                System.Text.Json.JsonSerializer.Serialize(relayRequest))!;
            Assert.Equal(relayRequest.SessionId, agentRequest.SessionId);
            Assert.Equal(relayRequest.HasVerifiedGrant, agentRequest.HasVerifiedGrant);

            AgentRequestContext? observed = null;
            var bearer = new BearerTokenMiddleware(context =>
            {
                observed = AgentRequestContextAccessor.Ambient;
                return Task.CompletedTask;
            }, authenticator);

            await bearer.InvokeAsync(CreateAgentContext(agentRequest, authenticator), credential);
            return Assert.IsType<AgentRequestContext>(observed);
        }

        var first = await Forward("chat-first", chatGpt);
        var next = await Forward("chat-next", chatGpt);
        var other = await Forward("gemini", gemini);
        var another = await Forward("chat-other-grant", otherChatGptGrant);
        var explicitSession = await Forward("chat-explicit", chatGpt, "explicit-session");

        Assert.NotEqual(first.SessionId, next.SessionId);
        Assert.Equal(first.ClientKey, next.ClientKey);
        Assert.True(first.HasVerifiedGrant);
        Assert.Null(first.ResourceSessionId);
        Assert.Null(next.ResourceSessionId);
        Assert.Null(other.ResourceSessionId);
        Assert.NotEqual(first.ClientKey, other.ClientKey);
        Assert.NotEqual(first.ClientKey, another.ClientKey);
        Assert.Equal("explicit-session", explicitSession.ResourceSessionId);
        var echoed = await Forward("chat-echoed", chatGpt, first.SessionId);
        Assert.Equal(first.SessionId, echoed.SessionId);
        Assert.Null(echoed.ResourceSessionId);

        var legacyApiKey = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agent", "owner", ["mcp"])));
        var unscoped = await Forward("api-key-legacy", legacyApiKey);
        var forged = await Forward("api-key-legacy-marker", legacyApiKey, first.SessionId);
        Assert.False(legacyApiKey.HasVerifiedGrant);
        Assert.False(unscoped.HasVerifiedGrant);
        Assert.Equal(unscoped.SessionId, unscoped.ResourceSessionId);
        Assert.Equal(forged.SessionId, forged.ResourceSessionId);
        Assert.NotEqual(first.SessionId, forged.SessionId);

        var apiKey = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agt_target", "owner", ["mcp:read", "mcp:write"], "0123456789abcdef0123456789abcdef")));
        var renewedApiKey = McpClientIdentity.FromPrincipal(RelayApiKeyRequest.CreatePrincipal(
            new RelayApiKeyAuthenticationResult("agt_target", "owner", ["mcp:read", "mcp:write"], "fedcba9876543210fedcba9876543210")));
        var apiWindowList = await Forward("api-window-list", apiKey);
        var apiWindowFocus = await Forward("api-window-focus", apiKey);
        var apiScreenCapture = await Forward("api-screen-capture", apiKey);
        var apiRelease = await Forward("api-release", apiKey);
        var apiExplicit = await Forward("api-explicit", apiKey, "explicit-api-session");
        var apiRenewedCall = await Forward("api-renewed", renewedApiKey);

        Assert.True(apiKey.HasVerifiedGrant);
        Assert.Equal(RelayApiKeyRequest.ClientDisplayName, apiWindowList.ClientName);
        Assert.Equal(apiWindowList.ClientKey, apiWindowFocus.ClientKey);
        Assert.NotEqual(apiWindowList.SessionId, apiWindowFocus.SessionId);
        Assert.Null(apiWindowList.ResourceSessionId);
        Assert.Null(apiWindowFocus.ResourceSessionId);
        Assert.Null(apiScreenCapture.ResourceSessionId);
        Assert.Null(apiRelease.ResourceSessionId);
        Assert.Equal("explicit-api-session", apiExplicit.ResourceSessionId);
        Assert.NotEqual(apiWindowList.ClientKey, apiRenewedCall.ClientKey);
        Assert.NotEqual(apiWindowList.ClientKey, first.ClientKey);

        var tempDir = Path.Combine(Path.GetTempPath(), "matemcp-api-key-lease-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var computerUse = new ComputerUseSessionManager(tempDir);
            var listed = computerUse.Touch("view", "visible windows", apiWindowList);
            Assert.Equal(RelayApiKeyRequest.ClientDisplayName, listed.OwnerClientName);

            computerUse.EnsureAvailable(apiWindowFocus);
            var focused = computerUse.Touch("input", "Activate window", apiWindowFocus);
            Assert.Equal(listed.SessionId, focused.SessionId);

            var captured = computerUse.Touch("view", "Capture window", apiScreenCapture);
            Assert.Equal(listed.SessionId, captured.SessionId);

            var oauthConflict = Assert.Throws<InvalidOperationException>(() => computerUse.EnsureAvailable(first));
            Assert.Contains(RelayApiKeyRequest.ClientDisplayName, oauthConflict.Message, StringComparison.Ordinal);
            Assert.Throws<UnauthorizedAccessException>(() => computerUse.Release(first));
            Assert.Throws<InvalidOperationException>(() => computerUse.EnsureAvailable(apiRenewedCall));
            Assert.Throws<UnauthorizedAccessException>(() => computerUse.Release(apiRenewedCall));
            Assert.Throws<InvalidOperationException>(() => computerUse.EnsureAvailable(apiExplicit));

            computerUse.Release(apiRelease);
            computerUse.EnsureAvailable(first);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static McpClientIdentity CreateIdentity(string clientId, string grantId, string name)
    {
        var identity = new ClaimsIdentity("Bearer");
        identity.AddClaim(new Claim("matemcp_client_id", clientId));
        identity.AddClaim(new Claim("matemcp_authorization_id", grantId));
        identity.AddClaim(new Claim("matemcp_client_name", name));
        return McpClientIdentity.FromPrincipal(new ClaimsPrincipal(identity));
    }

    private static AgentRelayRequest CreateRelayRequest(string requestId, McpClientIdentity identity, string sessionId)
        => new(
            requestId,
            "POST",
            "/mcp",
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Mcp-Session-Id"] = [sessionId]
            },
            null,
            $"operation-{requestId}",
            identity.ClientKey,
            identity.ClientName);

    private static DefaultHttpContext CreateAgentContext(AgentRelayRequest request,
        AgentRequestContextAuthenticator authenticator)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/mcp")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", "integration-local-token") }
        };

        authenticator.AddHeaders(
            message,
            request.ClientKey ?? "legacy-relay",
            request.ClientName ?? "Legacy Relay client",
            request.SessionId,
            request.Id,
            request.OperationId ?? request.Id,
            request.HasVerifiedGrant);

        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        foreach (var header in message.Headers)
            context.Request.Headers[header.Key] = new StringValues(header.Value.ToArray());
        return context;
    }

    private static TaskCompletionSource<AgentRequestContext> NewContextSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
