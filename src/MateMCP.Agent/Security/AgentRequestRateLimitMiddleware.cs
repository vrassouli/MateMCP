using MateMCP.Agent.Context;

namespace MateMCP.Agent.Security;

public sealed class AgentRequestRateLimitMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        AgentRequestContextAccessor requestContext,
        AgentRequestRateLimiter limiter)
    {
        if (context.Request.Path.StartsWithSegments("/mcp"))
        {
            var clientKey = requestContext.Current?.ClientKey ?? "local";
            if (!limiter.TryAcquire(clientKey, out var retryAfter, out var clientLimitExceeded))
            {
                var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "rate_limited",
                    scope = clientLimitExceeded ? "client" : "agent",
                    retryAfterSeconds = seconds
                }, context.RequestAborted);
                return;
            }
        }

        await next(context);
    }
}