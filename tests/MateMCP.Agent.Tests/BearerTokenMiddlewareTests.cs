using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using MateMCP.Agent.Security;

namespace MateMCP.Agent.Tests;

public sealed class BearerTokenMiddlewareTests
{
    [Fact]
    public async Task Valid_mcp_bearer_sets_authenticated_local_client_principal()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Headers.Authorization = "Bearer test-local-token";
        var nextCalled = false;
        var middleware = new BearerTokenMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, new AgentRequestContextAuthenticator());

        await middleware.InvokeAsync(context, new LocalAccessCredential("test-local-token"));

        Assert.True(nextCalled);
        Assert.True(context.User.Identity?.IsAuthenticated);
        Assert.Equal("MateMCP.LocalBearer", context.User.Identity?.AuthenticationType);
        Assert.Equal("local-mcp-client", context.User.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("MateMCP local MCP client", context.User.Identity?.Name);
        Assert.False(context.User.IsInRole("admin"));
        Assert.False(context.User.IsInRole("Administrator"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer wrong-token")]
    [InlineData("Basic test-local-token")]
    public async Task Invalid_mcp_authorization_is_rejected_without_principal(string? authorization)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        if (authorization is not null)
            context.Request.Headers.Authorization = authorization;
        var nextCalled = false;
        var middleware = new BearerTokenMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, new AgentRequestContextAuthenticator());

        await middleware.InvokeAsync(context, new LocalAccessCredential("test-local-token"));

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.False(context.User.Identity?.IsAuthenticated);
    }

    [Fact]
    public async Task Non_mcp_requests_are_not_assigned_a_local_mcp_principal()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/health";
        var nextCalled = false;
        var middleware = new BearerTokenMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }, new AgentRequestContextAuthenticator());

        await middleware.InvokeAsync(context, new LocalAccessCredential("test-local-token"));

        Assert.True(nextCalled);
        Assert.False(context.User.Identity?.IsAuthenticated);
    }
}
