using MateMCP.Agent.Configuration;
using Microsoft.AspNetCore.Http.Features;

namespace MateMCP.Agent.Security;

/// <summary>Enforce the operational body limit before the MCP transport reads the body.</summary>
public sealed class AgentMcpBodyLimitMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, AgentRuntimeLimitsProvider provider)
    {
        if (context.Request.Path.StartsWithSegments("/mcp"))
        {
            var limit = provider.Current.Operational?.MaxMcpRequestBytes ?? 4 * 1024 * 1024;
            if (context.Request.ContentLength > limit)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false })
                feature.MaxRequestBodySize = Math.Min(feature.MaxRequestBodySize ?? limit, limit);
        }
        await next(context);
    }
}