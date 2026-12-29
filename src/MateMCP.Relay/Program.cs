using System.Diagnostics;
using System.Net;
using System.Threading.RateLimiting;
using System.Net.WebSockets;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MateMCP.Relay;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
RelayLoggingConfiguration.Configure(builder.Logging);
builder.Services.Configure<RelayOptions>(builder.Configuration.GetSection(RelayOptions.SectionName));
builder.Services.AddSingleton<RelayInstanceIdentity>();
builder.Services.AddSingleton<AgentRegistry>();
builder.Services.AddSingleton<AgentActivityReporter>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentActivityReporter>());
builder.Services.AddHostedService<AgentPresenceLeaseService>();
builder.Services.AddHostedService<RelayRuntimeLimitsSyncService>();
builder.Services.AddHttpClient("control-plane", client => client.BaseAddress = new Uri((builder.Configuration["Relay:ControlPlaneUrl"] ?? "https://api.matemcp.com").TrimEnd('/') + "/"));
builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
    RelayForwardedHeadersConfiguration.Configure(forwarded, builder.Configuration));

builder.Services.AddRateLimiter(rateLimiter =>
{
    rateLimiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    rateLimiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (!context.Request.Path.StartsWithSegments("/mcp") || !RelayApiKeyRequest.HasApiKey(context.Request))
            return RateLimitPartition.GetNoLimiter("not-api-key-authenticated");

        var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetTokenBucketLimiter(clientIp, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = 300,
            TokensPerPeriod = 300,
            ReplenishmentPeriod = TimeSpan.FromMinutes(1),
            AutoReplenishment = true,
            QueueLimit = 0
        });
    });
});

var options = builder.Configuration.GetSection(RelayOptions.SectionName).Get<RelayOptions>() ?? new RelayOptions();
if (options.InternalApiKey == "change-me")
    throw new InvalidOperationException("Configure Relay:InternalApiKey.");

var publicBaseUrl = options.PublicBaseUrl.TrimEnd('/');
var authorizationServerIssuer = OAuthDiscovery.NormalizeIssuer(options.AuthorizationServerUrl);

builder.Services.AddOpenIddict().AddValidation(validation =>
{
    validation.SetIssuer(new Uri(authorizationServerIssuer));
    validation.UseSystemNetHttp();
    validation.UseAspNetCore();
});

var app = builder.Build();
app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/mcp") && RelayApiKeyRequest.HasApiKey(context.Request))
    {
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
    }
    await next();
});
app.UseRateLimiter();
var logger = app.Logger;
var relayInstance = app.Services.GetRequiredService<RelayInstanceIdentity>();
logger.LogInformation(
    "MateMCP Relay starting: instance={RelayInstanceId}; processId={ProcessId}; startedAt={StartedAt:O}",
    relayInstance.InstanceId,
    Environment.ProcessId,
    relayInstance.StartedAt);
logger.LogWarning(
    "Relay AgentRegistry is process-local; run a single Relay instance unless distributed Agent connection ownership/routing is implemented. instance={RelayInstanceId}",
    relayInstance.InstanceId);

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(20),
    KeepAliveTimeout = TimeSpan.FromSeconds(20)
});

app.Use(async (context, next) =>
{
    var correlationId = context.TraceIdentifier;
    context.Response.Headers["X-MateMCP-Request-Id"] = correlationId;
    context.Response.Headers["X-MateMCP-Relay-Instance"] = relayInstance.InstanceId;
    var started = Stopwatch.GetTimestamp();
    try
    {
        await next();
    }
    finally
    {
        if (context.Request.Path.StartsWithSegments("/mcp") || context.Request.Path.StartsWithSegments("/.well-known"))
        {
            logger.LogInformation(
                "Remote MCP request {RequestId}: stage={Stage}; {Method} {Path} -> {StatusCode} in {ElapsedMs:F1} ms; accept={Accept}; contentType={ContentType}; protocol={ProtocolVersion}; auth={HasAuthorization}; redirect={Redirect}; relayInstance={RelayInstanceId}",
                correlationId,
                McpRequestDiagnostics.Stage(context.Request.Path),
                context.Request.Method,
                context.Request.Path,
                context.Response.StatusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                McpRequestDiagnostics.SafeHeader(context.Request.Headers.Accept.ToString()),
                McpRequestDiagnostics.SafeHeader(context.Request.ContentType),
                McpRequestDiagnostics.SafeHeader(context.Request.Headers["MCP-Protocol-Version"].ToString()),
                context.Request.Headers.ContainsKey("Authorization"),
                McpRequestDiagnostics.SafeRedirect(context.Response.Headers.Location.ToString()),
                relayInstance.InstanceId);
        }
    }
});

app.MapGet("/health", () => Results.Ok(new
{
    service = "MateMCP.Relay",
    status = "ok",
    instanceId = relayInstance.InstanceId,
    processId = Environment.ProcessId,
    startedAt = relayInstance.StartedAt
}));

// OAuth protected-resource metadata is published only for actual MCP resources (/mcp and /mcp/{deviceId}).
// The origin root is not an MCP resource. Leaving it unmapped prevents discovery clients from falling back
// to a misleading root resource when an API-key-only route has no OAuth metadata.

app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Ok(new
{
    resource = $"{publicBaseUrl}/mcp",
    authorization_servers = new[] { authorizationServerIssuer },
    scopes_supported = options.OAuthScopes,
    bearer_methods_supported = new[] { "header" },
    resource_documentation = "https://github.com/vrassouli/MateMCP"
}));

app.MapGet("/.well-known/oauth-protected-resource/mcp/{deviceId}", (string deviceId) => Results.Ok(new
{
    resource = $"{publicBaseUrl}/mcp/{deviceId}",
    authorization_servers = new[] { authorizationServerIssuer },
    scopes_supported = options.OAuthScopes,
    bearer_methods_supported = new[] { "header" }
}));

app.Map("/relay/agent/{deviceId}", async (HttpContext context, string deviceId, AgentRegistry registry, IHttpClientFactory clients, AgentActivityReporter activity) =>
{
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    var credential = Bearer(context);
    if (credential is null || !await AuthenticateAgentAsync(clients, options, deviceId, credential, context.RequestAborted)) { context.Response.StatusCode = 401; return; }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var requestedConnectionId = context.Request.Headers["X-MateMCP-Agent-Connection-Id"].ToString();
    if (!registry.TryRegister(deviceId, socket, requestedConnectionId, context.RequestAborted, out var connection))
    {
        await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "device already connected", context.RequestAborted);
        return;
    }

    logger.LogInformation(
        "Agent relay WebSocket connected: device={DeviceId}; connection={ConnectionId}; connectedAt={ConnectedAt:O}; socketState={SocketState}; relayInstance={RelayInstanceId}",
        deviceId,
        connection.ConnectionId,
        connection.ConnectedAt,
        socket.State,
        relayInstance.InstanceId);

    activity.Record(
        deviceId,
        "connected",
        "success",
        "Relay connection",
        "Agent connected to the relay.",
        requestId: context.TraceIdentifier);

    using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
    var heartbeatTask = RunAgentHeartbeatAsync(clients, options, deviceId, credential, heartbeatCts.Token);
    var buffer = new byte[64 * 1024];
    WebSocketCloseStatus? closeStatus = null;
    string? closeReason = null;
    Exception? disconnectException = null;

    try
    {
        while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    closeStatus = result.CloseStatus;
                    closeReason = McpRequestDiagnostics.SafeHeader(result.CloseStatusDescription);
                    break;
                }
                ms.Write(buffer, 0, result.Count);
                if (ms.Length > options.MaxBodyBytes * 2L) throw new InvalidOperationException("Relay response too large.");
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close) break;

            var response = JsonSerializer.Deserialize(ms.ToArray(), RelayJsonContext.Default.RelayResponse);
            if (response is not null && !connection.Complete(response))
            {
                logger.LogInformation(
                    "Relay received a late/unmatched Agent response: device={DeviceId}; connection={ConnectionId}; relayRequestId={RelayRequestId}; pending={PendingCount}; relayInstance={RelayInstanceId}",
                    deviceId,
                    connection.ConnectionId,
                    response.Id,
                    connection.PendingRequestCount,
                    relayInstance.InstanceId);
            }
        }
    }
    catch (OperationCanceledException ex) when (context.RequestAborted.IsCancellationRequested)
    {
        disconnectException = ex;
    }
    catch (Exception ex)
    {
        disconnectException = ex;
        logger.LogWarning(ex,
            "Agent relay WebSocket receive loop failed: device={DeviceId}; connection={ConnectionId}; socketState={SocketState}; relayInstance={RelayInstanceId}",
            deviceId,
            connection.ConnectionId,
            socket.State,
            relayInstance.InstanceId);
    }
    finally
    {
        heartbeatCts.Cancel();
        try { await heartbeatTask; }
        catch (OperationCanceledException) when (heartbeatCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogDebug(ex,
                "Agent heartbeat task ended with an error during disconnect: device={DeviceId}; connection={ConnectionId}",
                deviceId,
                connection.ConnectionId);
        }

        connection.Disconnect();
        var enteredReconnectGrace = registry.Remove(deviceId, connection);
        var disconnectedAt = DateTimeOffset.UtcNow;
        logger.LogWarning(
            "Agent relay WebSocket disconnected: device={DeviceId}; connection={ConnectionId}; connectedAt={ConnectedAt:O}; disconnectedAt={DisconnectedAt:O}; lifetimeMs={LifetimeMs:F0}; socketState={SocketState}; closeStatus={CloseStatus}; closeReason={CloseReason}; exceptionType={ExceptionType}; exceptionMessage={ExceptionMessage}; enteredReconnectGrace={EnteredReconnectGrace}; relayInstance={RelayInstanceId}",
            deviceId,
            connection.ConnectionId,
            connection.ConnectedAt,
            disconnectedAt,
            (disconnectedAt - connection.ConnectedAt).TotalMilliseconds,
            socket.State,
            closeStatus?.ToString() ?? socket.CloseStatus?.ToString() ?? "none",
            string.IsNullOrWhiteSpace(closeReason) ? McpRequestDiagnostics.SafeHeader(socket.CloseStatusDescription) : closeReason,
            disconnectException?.GetType().Name ?? "none",
            disconnectException?.Message ?? "none",
            enteredReconnectGrace,
            relayInstance.InstanceId);

        activity.Record(
            deviceId,
            "disconnected",
            "warning",
            "Relay connection",
            enteredReconnectGrace
                ? "Agent disconnected; reconnect grace started."
                : "Agent disconnected.",
            (disconnectedAt - connection.ConnectedAt).TotalMilliseconds,
            context.TraceIdentifier);
    }
});

app.MapMethods("/mcp/{deviceId?}/{authMode?}", ["GET", "HEAD", "POST", "DELETE", "PUT", "PATCH", "OPTIONS"], async (HttpContext context, string? deviceId, string? authMode, AgentRegistry registry, IHttpClientFactory clients, AgentActivityReporter activity) =>
{
    if (HttpMethods.IsOptions(context.Request.Method))
    {
        context.Response.Headers["Allow"] = "GET, HEAD, POST, DELETE, PUT, PATCH, OPTIONS";
        return Results.NoContent();
    }

    var apiKeyOnlyEndpoint = string.Equals(authMode, "api-key", StringComparison.OrdinalIgnoreCase);
    if (authMode is not null && !apiKeyOnlyEndpoint) return Results.NotFound();
    if (apiKeyOnlyEndpoint && string.IsNullOrWhiteSpace(deviceId)) return Results.NotFound();

    var stableEndpoint = string.IsNullOrEmpty(deviceId);
    var hasApiKey = RelayApiKeyRequest.HasApiKey(context.Request);
    var useApiKeyAuthentication = hasApiKey || apiKeyOnlyEndpoint;
    var apiKeyAuthenticated = false;
    string? apiKeyFailureReason = null;
    ClaimsPrincipal? principal;

    if (useApiKeyAuthentication)
    {
        var outcome = await RelayApiKeyAuthenticator.AuthenticateAsync(
            context,
            deviceId,
            clients,
            options,
            context.RequestAborted);

        switch (outcome.Status)
        {
            case RelayApiKeyAuthenticationStatus.Authenticated:
                principal = outcome.Principal;
                apiKeyAuthenticated = principal is not null;
                break;
            case RelayApiKeyAuthenticationStatus.HttpsRequired:
                logger.LogWarning(
                    "Remote MCP API-key request rejected because HTTPS is required: {RequestId}; device={DeviceId}; forwardedProto={ForwardedProto}; remoteIp={RemoteIp}",
                    context.TraceIdentifier,
                    deviceId,
                    context.Request.Headers["X-Forwarded-Proto"].ToString(),
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                return Results.BadRequest(new { error = "https_required" });
            case RelayApiKeyAuthenticationStatus.ServiceUnavailable:
                logger.LogWarning(
                    "Remote MCP API-key validation unavailable {RequestId}: device={DeviceId}; reason={Reason}; relayInstance={RelayInstanceId}",
                    context.TraceIdentifier,
                    deviceId,
                    outcome.FailureReason,
                    relayInstance.InstanceId);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            case RelayApiKeyAuthenticationStatus.Unauthorized:
                principal = null;
                apiKeyFailureReason = outcome.FailureReason;
                break;
            default:
                principal = null;
                apiKeyFailureReason = "invalid_api_key_parameter";
                break;
        }
    }
    else
    {
        principal = await AuthenticateOAuthAsync(context);
    }
    var tokenAgentId = principal?.FindFirstValue("agent_id");
    var resolvedDeviceId = stableEndpoint ? tokenAgentId : deviceId;
    var requiredResource = stableEndpoint ? $"{publicBaseUrl}/mcp" : $"{publicBaseUrl}/mcp/{deviceId}";
    var audienceValid = apiKeyAuthenticated ||
        principal?.GetAudiences().Contains(requiredResource, StringComparer.Ordinal) == true;
    var controlPlaneAuthorized = apiKeyAuthenticated ||
        (principal is not null && !string.IsNullOrWhiteSpace(resolvedDeviceId) &&
         await AuthorizeAsync(clients, options, resolvedDeviceId, principal,
             RouteAwareAuthorization.GetGrantAuthorizationId(principal, stableEndpoint), context.RequestAborted));

    if (principal is null || string.IsNullOrWhiteSpace(resolvedDeviceId) ||
        (!stableEndpoint && !string.Equals(tokenAgentId, deviceId, StringComparison.Ordinal)) ||
        !audienceValid || !controlPlaneAuthorized)
    {
        var reason = apiKeyFailureReason ?? (principal is null
            ? "missing_or_invalid_access_token"
            : string.IsNullOrWhiteSpace(resolvedDeviceId)
                ? "token_agent_missing"
                : (!stableEndpoint && !string.Equals(tokenAgentId, deviceId, StringComparison.Ordinal))
                    ? "token_agent_mismatch"
                    : !audienceValid
                        ? "token_resource_mismatch"
                        : "control_plane_authorization_failed");
        logger.LogWarning(
            "Remote MCP authentication failed {RequestId}: {Method} {Path}; reason={Reason}; device={DeviceId}; stableEndpoint={StableEndpoint}; apiKeyAuth={ApiKeyAuth}; relayInstance={RelayInstanceId}",
            context.TraceIdentifier,
            context.Request.Method,
            context.Request.Path,
            reason,
            resolvedDeviceId ?? "none",
            stableEndpoint,
            useApiKeyAuthentication,
            relayInstance.InstanceId);
        if (!useApiKeyAuthentication)
        {
            context.Response.Headers.WWWAuthenticate = stableEndpoint
                ? OAuthDiscovery.BearerChallenge(publicBaseUrl, options.OAuthScopes)
                : OAuthDiscovery.BearerChallenge(publicBaseUrl, deviceId!, options.OAuthScopes);
        }
        return Results.Unauthorized();
    }
    var targetAgentId = resolvedDeviceId!;
    var operational = registry.ResolveRuntimeLimits(targetAgentId).Operational;
    var requestBodyLimit = Math.Min(options.MaxBodyBytes, operational?.MaxMcpRequestBytes ?? options.MaxBodyBytes);
    if (context.Request.ContentLength > requestBodyLimit) return Results.StatusCode(413);

    var requestBody = await BoundedMcpBody.ReadAsync(context.Request.Body, requestBodyLimit, context.RequestAborted);
    if (requestBody is null) return Results.StatusCode(413);
    if (!ScopeAllowsPayload(principal!, requestBody)) return Results.StatusCode(StatusCodes.Status403Forbidden);

    if (stableEndpoint && McpPublicEndpoint.TryGetProfileCallId(requestBody, out var profileCallId))
    {
        var userId = principal.FindFirstValue(OpenIddictConstants.Claims.Subject);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();

        var profileClient = clients.CreateClient("control-plane");
        using var profileRequest = new HttpRequestMessage(HttpMethod.Post, "internal/agents/profile")
        {
            Content = JsonContent.Create(new { agentId = targetAgentId, userId })
        };
        profileRequest.Headers.Add("X-MateMCP-Internal-Key", options.InternalApiKey);
        using var profileResponse = await profileClient.SendAsync(profileRequest, context.RequestAborted);
        if (!profileResponse.IsSuccessStatusCode)
        {
            logger.LogWarning(
                "Remote MCP profile lookup failed {RequestId}: device={DeviceId}; status={StatusCode}; relayInstance={RelayInstanceId}",
                context.TraceIdentifier, targetAgentId, (int)profileResponse.StatusCode, relayInstance.InstanceId);
            return Results.StatusCode(profileResponse.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
                ? StatusCodes.Status403Forbidden
                : StatusCodes.Status503ServiceUnavailable);
        }

        using var profileJson = await JsonDocument.ParseAsync(await profileResponse.Content.ReadAsStreamAsync(context.RequestAborted), cancellationToken: context.RequestAborted);
        context.Response.ContentType = "application/json";
        await context.Response.Body.WriteAsync(McpPublicEndpoint.CreateProfileCallResponse(profileCallId, profileJson.RootElement), context.RequestAborted);
        return Results.Empty;
    }

    if (!registry.TryGet(targetAgentId, out var agent))
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = registry.Snapshot(targetAgentId);
        if (snapshot.IsReconnectGraceActive(now))
        {
            var remaining = snapshot.ReconnectUntil!.Value - now;
            var retryAfterSeconds = Math.Clamp((int)Math.Ceiling(remaining.TotalSeconds), 1, 3);
            context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            logger.LogWarning(
                "Remote MCP agent_reconnecting {RequestId}: device={DeviceId}; relayInstance={RelayInstanceId}; registryCount={RegistryCount}; lastDisconnectedAt={LastDisconnectedAt:O}; reconnectUntil={ReconnectUntil:O}; retryAfterSeconds={RetryAfterSeconds}",
                context.TraceIdentifier,
                targetAgentId,
                relayInstance.InstanceId,
                snapshot.RegistryCount,
                snapshot.LastDisconnectedAt,
                snapshot.ReconnectUntil,
                retryAfterSeconds);
            activity.Record(targetAgentId, "request", "warning", "MCP request", "Agent is reconnecting.", requestId: context.TraceIdentifier);
            return Results.Json(new
            {
                error = "agent_reconnecting",
                retryAfterSeconds,
                reconnectUntil = snapshot.ReconnectUntil
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        logger.LogWarning(
            "Remote MCP device_offline {RequestId}: device={DeviceId}; relayInstance={RelayInstanceId}; registryCount={RegistryCount}; presenceState={PresenceState}; currentConnection={CurrentConnectionId}; currentSocketState={CurrentSocketState}",
            context.TraceIdentifier,
            targetAgentId,
            relayInstance.InstanceId,
            snapshot.RegistryCount,
            snapshot.State?.ToString() ?? "none",
            snapshot.CurrentConnectionId ?? "none",
            snapshot.SocketState?.ToString() ?? "none");
        activity.Record(targetAgentId, "request", "failure", "MCP request", "Agent is offline.", requestId: context.TraceIdentifier);
        return Results.NotFound(new { error = "device_offline" });
    }

    var requestedOperationId = context.Request.Headers["X-MateMCP-Operation-Id"].ToString();
    string operationId;
    if (string.IsNullOrWhiteSpace(requestedOperationId))
    {
        operationId = Guid.NewGuid().ToString("N");
    }
    else if (Guid.TryParse(requestedOperationId, out var parsedOperationId))
    {
        operationId = parsedOperationId.ToString("N");
    }
    else
    {
        return Results.BadRequest(new { error = "invalid_operation_id", description = "X-MateMCP-Operation-Id must be a GUID." });
    }
    context.Response.Headers["X-MateMCP-Operation-Id"] = operationId;

    var activityOperation = McpActivityOperation.Describe(context.Request.Method, requestBody);
    var activityStarted = Stopwatch.GetTimestamp();
    var clientIdentity = McpClientIdentity.FromPrincipal(principal!);

    var headers = context.Request.Headers
        .Where(h => !string.Equals(h.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(h.Key, "X-MateMCP-Operation-Id", StringComparison.OrdinalIgnoreCase)
                    && !McpClientIdentity.IsReservedHeader(h.Key))
        .ToDictionary(
            h => h.Key,
            h => h.Value.Select(v => v ?? string.Empty).ToArray(),
            StringComparer.OrdinalIgnoreCase);
    var request = new RelayRequest(
        Guid.NewGuid().ToString("N"),
        context.Request.Method,
        "/mcp" + (apiKeyAuthenticated ? RelayApiKeyRequest.RemoveApiKey(context.Request.Query) : context.Request.QueryString),
        headers,
        requestBody.Length == 0 ? null : Convert.ToBase64String(requestBody),
        operationId,
        clientIdentity.ClientKey,
        clientIdentity.ClientName)
    {
        SessionId = RelayRequest.ResolveSessionId(headers, !apiKeyAuthenticated && clientIdentity.HasVerifiedGrant),
        HasVerifiedGrant = !apiKeyAuthenticated && clientIdentity.HasVerifiedGrant
    };

    RelayResponse response;
    try
    {
        response = await SendWithRecoveryAsync(
            registry,
            agent,
            request,
            operational?.RelayRequestTimeoutSeconds ?? options.RequestTimeoutSeconds,
            operational?.AgentReconnectGraceSeconds ?? options.AgentReconnectGraceSeconds,
            logger,
            context.TraceIdentifier,
            targetAgentId,
            relayInstance.InstanceId,
            context.RequestAborted);
        if (stableEndpoint && McpPublicEndpoint.IsToolsListRequest(requestBody))
            response = McpPublicEndpoint.AddProfileTool(response);
    }
    catch (TimeoutException)
    {
        logger.LogWarning(
            "Remote MCP upstream timeout {RequestId}: device={DeviceId}; operation={OperationId}; relayInstance={RelayInstanceId}",
            context.TraceIdentifier,
            targetAgentId,
            operationId,
            relayInstance.InstanceId);
        activity.Record(targetAgentId, "request", "failure", activityOperation, "Agent request timed out.", Stopwatch.GetElapsedTime(activityStarted).TotalMilliseconds, context.TraceIdentifier);
        return Results.StatusCode(504);
    }
    catch (AgentTransportLostException ex)
    {
        logger.LogWarning(ex,
            "Remote MCP Agent recovery exhausted {RequestId}: device={DeviceId}; operation={OperationId}; relayInstance={RelayInstanceId}",
            context.TraceIdentifier,
            targetAgentId,
            operationId,
            relayInstance.InstanceId);
        activity.Record(targetAgentId, "request", "failure", activityOperation, "Agent connection was lost before the request completed.", Stopwatch.GetElapsedTime(activityStarted).TotalMilliseconds, context.TraceIdentifier);
        return Results.Json(new { error = "agent_connection_lost", operationId }, statusCode: StatusCodes.Status502BadGateway);
    }

    var activityProject = response.Headers.TryGetValue("X-MateMCP-Activity-Project", out var activityProjectValues)
        ? activityProjectValues.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
        : null;
    activity.Record(targetAgentId, "request", response.StatusCode >= 400 ? "failure" : "success", activityOperation,
        response.StatusCode >= 400 ? $"Agent returned HTTP {response.StatusCode}." : "Completed successfully.",
        Stopwatch.GetElapsedTime(activityStarted).TotalMilliseconds, context.TraceIdentifier, activityProject,
        clientIdentity.ClientKey, clientIdentity.ClientName, request.SessionId);

    context.Response.StatusCode = response.StatusCode;
    foreach (var h in response.Headers)
        if (!string.Equals(h.Key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(h.Key, "X-MateMCP-Activity-Project", StringComparison.OrdinalIgnoreCase))
            context.Response.Headers[h.Key] = h.Value;
    if (response.BodyBase64 is not null && !HttpMethods.IsHead(context.Request.Method))
        await context.Response.Body.WriteAsync(Convert.FromBase64String(response.BodyBase64), context.RequestAborted);
    return Results.Empty;
});

app.Run();

static async Task<ClaimsPrincipal?> AuthenticateOAuthAsync(HttpContext context)
{
    var result = await context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
    return result.Succeeded && result.Principal?.Identity?.IsAuthenticated == true ? result.Principal : null;
}

static string? Bearer(HttpContext context)
{
    var auth = context.Request.Headers.Authorization.ToString();
    return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : null;
}

static async Task<RelayResponse> SendWithRecoveryAsync(
    AgentRegistry registry,
    AgentConnection initialAgent,
    RelayRequest initialRequest,
    int requestTimeoutSeconds,
    int reconnectGraceSeconds,
    ILogger logger,
    string requestId,
    string deviceId,
    string relayInstanceId,
    CancellationToken cancellationToken)
{
    var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, requestTimeoutSeconds));
    var agent = initialAgent;
    var request = initialRequest;

    while (true)
    {
        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new TimeoutException();

        try
        {
            return await agent.SendAsync(request, remaining, cancellationToken);
        }
        catch (Exception ex) when (IsRecoverableTransportFailure(ex, agent))
        {
            var now = DateTimeOffset.UtcNow;
            var snapshot = registry.Snapshot(deviceId);
            var reconnectUntil = snapshot.ReconnectUntil ?? now.AddSeconds(Math.Max(0, reconnectGraceSeconds));
            var waitUntil = deadline < reconnectUntil ? deadline : reconnectUntil;
            var wait = waitUntil - now;

            logger.LogWarning(ex,
                "Remote MCP waiting for Agent reconnect {RequestId}: device={DeviceId}; oldConnection={ConnectionId}; operation={OperationId}; relayRequestId={RelayRequestId}; reconnectUntil={ReconnectUntil:O}; relayInstance={RelayInstanceId}",
                requestId,
                deviceId,
                agent.ConnectionId,
                request.OperationId ?? request.Id,
                request.Id,
                reconnectUntil,
                relayInstanceId);

            if (wait <= TimeSpan.Zero)
                throw new AgentTransportLostException(deviceId, agent.ConnectionId, ex);

            var replacement = await registry.WaitForOnlineAsync(deviceId, agent.ConnectionId, wait, cancellationToken);
            if (replacement is null)
                throw new AgentTransportLostException(deviceId, agent.ConnectionId, ex);

            agent = replacement;
            request = request with { Id = Guid.NewGuid().ToString("N") };
            logger.LogInformation(
                "Remote MCP recovering operation on replacement Agent connection {RequestId}: device={DeviceId}; connection={ConnectionId}; operation={OperationId}; relayRequestId={RelayRequestId}; relayInstance={RelayInstanceId}",
                requestId,
                deviceId,
                agent.ConnectionId,
                request.OperationId ?? request.Id,
                request.Id,
                relayInstanceId);
        }
    }
}

static bool IsRecoverableTransportFailure(Exception exception, AgentConnection agent)
    => exception is AgentTransportLostException
       || exception is WebSocketException
       || (exception is InvalidOperationException && agent.Socket.State != WebSocketState.Open);

static async Task<bool> AuthenticateAgentAsync(IHttpClientFactory factory, RelayOptions options, string agentId, string credential, CancellationToken ct)
{
    var client = factory.CreateClient("control-plane");
    using var request = new HttpRequestMessage(HttpMethod.Post, "internal/agents/authenticate") { Content = JsonContent.Create(new { agentId, credential }) };
    request.Headers.Add("X-MateMCP-Internal-Key", options.InternalApiKey);
    using var response = await client.SendAsync(request, ct);
    return response.IsSuccessStatusCode;
}

static async Task RunAgentHeartbeatAsync(IHttpClientFactory factory, RelayOptions options, string agentId, string credential, CancellationToken ct)
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
    try
    {
        while (await timer.WaitForNextTickAsync(ct))
        {
            using var heartbeatTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeatTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await AuthenticateAgentAsync(factory, options, agentId, credential, heartbeatTimeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch (HttpRequestException)
            {
            }
        }
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
    }
}

static async Task<bool> AuthorizeAsync(
    IHttpClientFactory factory,
    RelayOptions options,
    string agentId,
    ClaimsPrincipal principal,
    string? authorizationId,
    CancellationToken ct)
{
    var userId = principal.FindFirstValue(OpenIddict.Abstractions.OpenIddictConstants.Claims.Subject);
    if (string.IsNullOrWhiteSpace(userId)) return false;

    var client = factory.CreateClient("control-plane");
    using var request = new HttpRequestMessage(HttpMethod.Post, "internal/agents/authorize")
    {
        Content = JsonContent.Create(new
        {
            agentId,
            userId,
            scopes = principal.GetScopes(),
            authorizationId
        })
    };
    request.Headers.Add("X-MateMCP-Internal-Key", options.InternalApiKey);
    using var response = await client.SendAsync(request, ct);
    return response.IsSuccessStatusCode;
}

static bool ScopeAllowsPayload(ClaimsPrincipal principal, byte[] body)
{
    if (body.Length == 0) return principal.HasScope("mcp:read");
    try
    {
        using var document = JsonDocument.Parse(body);
        var calls = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().ToArray() : [document.RootElement];
        foreach (var call in calls)
        {
            if (!call.TryGetProperty("method", out var method) || method.GetString() != "tools/call")
            {
                if (!principal.HasScope("mcp:read")) return false;
                continue;
            }
            var name = call.TryGetProperty("params", out var parameters) && parameters.TryGetProperty("name", out var tool) ? tool.GetString() : null;
            var required = McpScopePolicy.RequiredScopeForTool(name);
            if (!principal.HasScope(required)) return false;
        }
        return true;
    }
    catch (JsonException) { return false; }
}
