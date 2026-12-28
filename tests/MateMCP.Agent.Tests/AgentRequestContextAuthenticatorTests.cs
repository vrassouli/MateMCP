using MateMCP.Agent.Context;
using MateMCP.Agent.Security;
using Microsoft.AspNetCore.Http;

namespace MateMCP.Agent.Tests;

public sealed class AgentRequestContextAuthenticatorTests
{
    [Fact]
    public void Signed_relay_context_round_trips_and_preserves_client_session()
    {
        var authenticator = new AgentRequestContextAuthenticator();
        using var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/mcp");
        authenticator.AddHeaders(message, "mcp_1234567890abcdef", "ChatGPT", "session-1", "request-1", "operation-1");

        var headers = new HeaderDictionary();
        foreach (var header in message.Headers)
            headers[header.Key] = header.Value.ToArray();

        Assert.True(authenticator.TryRead(headers, out var context));
        Assert.Equal("mcp_1234567890abcdef", context.ClientKey);
        Assert.Equal("ChatGPT", context.ClientName);
        Assert.Equal("session-1", context.SessionId);
        Assert.Equal("request-1", context.RequestId);
        Assert.Equal("operation-1", context.OperationId);
        Assert.True(context.IsRelayed);
    }

    [Fact]
    public void Stateless_relay_resource_scope_is_distinct_from_approval_session()
    {
        var authenticator = new AgentRequestContextAuthenticator();
        var session = "relay-stateless-" + Guid.NewGuid().ToString("N");
        using var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/mcp");
        authenticator.AddHeaders(message, "mcp_grant", "ChatGPT", session, "request-1", "operation-1", hasVerifiedGrant: true);
        var headers = new HeaderDictionary();
        foreach (var header in message.Headers)
            headers[header.Key] = header.Value.ToArray();

        Assert.True(authenticator.TryRead(headers, out var context));
        Assert.Equal(session, context.SessionId);
        Assert.True(context.HasVerifiedGrant);
        Assert.Null(context.ResourceSessionId);
        Assert.Equal(session, (context with { HasVerifiedGrant = false }).ResourceSessionId);
        var other = context with { SessionId = "relay-stateless-" + Guid.NewGuid().ToString("N") };
        Assert.Null(other.ResourceSessionId);
        Assert.NotEqual(context.SessionId, other.SessionId);
        Assert.Equal("explicit-session", (context with { SessionId = "explicit-session" }).ResourceSessionId);
        Assert.Equal(session, (context with { ClientKey = "legacy-relay" }).ResourceSessionId);
        Assert.Equal(session, (context with { IsRelayed = false }).ResourceSessionId);
        Assert.Equal("relay-stateless-invalid", (context with { SessionId = "relay-stateless-invalid" }).ResourceSessionId);

        headers[AgentRequestContextAuthenticator.VerifiedGrantHeader] = "0";
        Assert.False(authenticator.TryRead(headers, out _));

        authenticator.AddHeaders(message, "mcp_grant", "ChatGPT", session, "request-2", "operation-2");
        headers.Clear();
        foreach (var header in message.Headers)
            headers[header.Key] = header.Value.ToArray();

        Assert.True(authenticator.TryRead(headers, out var legacy));
        Assert.False(legacy.HasVerifiedGrant);
        Assert.Equal(session, legacy.ResourceSessionId);
        headers[AgentRequestContextAuthenticator.VerifiedGrantHeader] = "1";
        Assert.False(authenticator.TryRead(headers, out _));
    }

    [Fact]
    public void Ambient_context_is_scoped_and_restored_without_http_context()
    {
        var accessor = new AgentRequestContextAccessor(new HttpContextAccessor());
        var chatGpt = new AgentRequestContext("mcp_chatgpt", "ChatGPT", "session-a", "request-a", "operation-a", true);
        var gemini = new AgentRequestContext("mcp_gemini", "Gemini", "session-b", "request-b", "operation-b", true);

        Assert.Null(accessor.Current);
        using (AgentRequestContextAccessor.PushAmbient(chatGpt))
        {
            Assert.Equal(chatGpt, accessor.Current);
            using (AgentRequestContextAccessor.PushAmbient(gemini))
                Assert.Equal(gemini, accessor.Current);
            Assert.Equal(chatGpt, accessor.Current);
        }

        Assert.Null(accessor.Current);
    }
    [Fact]
    public void Tampered_context_is_rejected()
    {
        var authenticator = new AgentRequestContextAuthenticator();
        using var message = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1/mcp");
        authenticator.AddHeaders(message, "mcp_1234567890abcdef", "ChatGPT", "session-1", "request-1", "operation-1");

        var headers = new HeaderDictionary();
        foreach (var header in message.Headers)
            headers[header.Key] = header.Value.ToArray();
        headers[AgentRequestContextAuthenticator.ClientNameHeader] = "Gemini";

        Assert.False(authenticator.TryRead(headers, out _));
    }

    [Fact]
    public void Invalid_context_headers_are_detected_and_rejected()
    {
        Assert.True(AgentRequestContextAuthenticator.IsReservedHeader(AgentRequestContextAuthenticator.ClientKeyHeader));
        Assert.True(AgentRequestContextAuthenticator.HasContextHeaders(
            new HeaderDictionary { [AgentRequestContextAuthenticator.ClientKeyHeader] = "mcp_forged" }));
    }
}
