using MateMCP.Agent.Context;

namespace MateMCP.Agent.Security;

public sealed class AgentRequestConcurrencyMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        AgentRequestContextAccessor requestContext,
        AgentRequestConcurrencyLimiter limiter)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }

        var clientKey = requestContext.Current?.ClientKey ?? "local";
        using var lease = await limiter.AcquireAsync(clientKey, context.RequestAborted);
        await next(context);
    }
}