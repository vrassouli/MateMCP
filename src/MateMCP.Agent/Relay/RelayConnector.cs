using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MateMCP.Agent.Projects;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Security;

namespace MateMCP.Agent.Relay;

public sealed class RelayConnector(
    IOptionsMonitor<Configuration.MateOptions> options,
    AgentCredentialStore credentials,
    LocalAccessCredential localAccess,
    AgentRequestContextAuthenticator requestContextAuthenticator,
    ProjectRegistry projects,
    ILogger<RelayConnector> logger,
    ILoggerFactory loggerFactory,
    AgentRuntimeLimitsProvider runtimeLimits) : BackgroundService
{
    internal const string ActivityProjectHeader = "X-MateMCP-Activity-Project";
    private readonly HttpClient _http = new();
    private readonly RelayOperationRegistry _operations = new(loggerFactory.CreateLogger<RelayOperationRegistry>());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reconnectAttempt = 0;
        DateTimeOffset? offlineSince = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            var current = options.CurrentValue;
            if (!current.Relay.Enabled || string.IsNullOrWhiteSpace(current.Relay.Url) || string.IsNullOrWhiteSpace(current.Relay.DeviceId))
            {
                reconnectAttempt = 0;
                offlineSince = null;
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                continue;
            }

            var connectionId = Guid.NewGuid().ToString("N");
            var attempt = reconnectAttempt + 1;
            logger.LogInformation(
                "Relay connect attempt: device={DeviceId}; agentConnection={ConnectionId}; attempt={ReconnectAttempt}; relay={RelayUrl}",
                current.Relay.DeviceId,
                connectionId,
                attempt,
                current.Relay.Url);

            try
            {
                await RunConnectionAsync(current, connectionId, attempt, offlineSince, () =>
                {
                    offlineSince = null;
                    reconnectAttempt = 0;
                }, stoppingToken);
                if (stoppingToken.IsCancellationRequested) break;

                offlineSince ??= DateTimeOffset.UtcNow;
                reconnectAttempt++;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                offlineSince ??= DateTimeOffset.UtcNow;
                reconnectAttempt++;
                logger.LogWarning(ex,
                    "Relay connection lost; reconnecting: device={DeviceId}; agentConnection={ConnectionId}; attempt={ReconnectAttempt}; exceptionType={ExceptionType}; exceptionMessage={ExceptionMessage}",
                    current.Relay.DeviceId,
                    connectionId,
                    attempt,
                    ex.GetType().Name,
                    ex.Message);
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                var delay = ComputeReconnectDelay(reconnectAttempt, Random.Shared.NextDouble());
                logger.LogInformation(
                    "Relay reconnect backoff: device={DeviceId}; failureCount={FailureCount}; delayMs={DelayMs:F0}",
                    current.Relay.DeviceId,
                    reconnectAttempt,
                    delay.TotalMilliseconds);
                await Task.Delay(delay, stoppingToken);
            }
        }
    }

    internal static TimeSpan ComputeReconnectDelay(int failureCount, double jitterUnit)
    {
        var normalizedFailures = Math.Max(1, failureCount);
        var exponent = Math.Min(normalizedFailures - 1, 4);
        var baseMilliseconds = Math.Min(8_000d, 500d * Math.Pow(2, exponent));
        var normalizedJitter = Math.Clamp(jitterUnit, 0d, 1d);
        var jitterFactor = 0.8d + (normalizedJitter * 0.4d);
        return TimeSpan.FromMilliseconds(Math.Min(8_000d, baseMilliseconds * jitterFactor));
    }

    private async Task RunConnectionAsync(
        Configuration.MateOptions current,
        string connectionId,
        int reconnectAttempt,
        DateTimeOffset? offlineSince,
        Action onConnected,
        CancellationToken ct)
    {
        var relayUrl = current.Relay.Url!;
        var deviceId = current.Relay.DeviceId!;
        var agentToken = await credentials.GetAsync(deviceId, ct) ?? throw new InvalidOperationException("Agent credential is missing from secure storage. Re-enroll this Agent.");

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {agentToken}");
        socket.Options.SetRequestHeader("X-MateMCP-Agent-Connection-Id", connectionId);
        var uri = new Uri($"{relayUrl.TrimEnd('/')}/relay/agent/{Uri.EscapeDataString(deviceId)}".Replace("https://", "wss://").Replace("http://", "ws://"));

        await socket.ConnectAsync(uri, ct);
        var connectedAt = DateTimeOffset.UtcNow;
        var offlineGap = offlineSince is null ? TimeSpan.Zero : connectedAt - offlineSince.Value;
        logger.LogInformation(
            "Connected to MateMCP Relay: device={DeviceId}; agentConnection={ConnectionId}; reconnectAttempt={ReconnectAttempt}; connectedAt={ConnectedAt:O}; elapsedOfflineMs={ElapsedOfflineMs:F0}",
            deviceId,
            connectionId,
            reconnectAttempt,
            connectedAt,
            Math.Max(0, offlineGap.TotalMilliseconds));
        onConnected();

        if (reconnectAttempt > 1)
        {
            logger.LogInformation(
                "Relay reconnect succeeded: device={DeviceId}; agentConnection={ConnectionId}; reconnectAttempt={ReconnectAttempt}; elapsedOfflineMs={ElapsedOfflineMs:F0}",
                deviceId, connectionId, reconnectAttempt, Math.Max(0, offlineGap.TotalMilliseconds));
        }

        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? transportFailure = null;
        var failureGate = new object();
        var maxConcurrency = runtimeLimits.Current.Agent.MaxConcurrentRequests;

        await using var scheduler = new RelayRequestScheduler(
            maxConcurrency,
            (request, workerToken) =>
            {
                logger.LogInformation(
                    "Relay request dispatched: device={DeviceId}; agentConnection={ConnectionId}; session={SessionId}; relayRequestId={RelayRequestId}; operation={OperationId}",
                    deviceId,
                    connectionId,
                    request.SessionId,
                    request.Id,
                    request.OperationId ?? request.Id);
                return _operations.ExecuteAsync(
                    request,
                    executionToken => ForwardAsync(request, current, executionToken),
                    ct,
                    workerToken);
            },
            async (response, sendToken) =>
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(response);
                await socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, sendToken);
            },
            connectionCts.Token,
            ex =>
            {
                lock (failureGate)
                {
                    transportFailure ??= ex;
                }
                try { socket.Abort(); } catch { }
                connectionCts.Cancel();
            },
            runtimeLimits);

        var buffer = new byte[Math.Max(64 * 1024, current.Relay.MaxMessageBytes)];
        WebSocketCloseStatus? closeStatus = null;
        string? closeReason = null;
        Exception? disconnectException = null;

        try
        {
            while (socket.State == WebSocketState.Open && !connectionCts.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), connectionCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeStatus = result.CloseStatus;
                        closeReason = SafeReason(result.CloseStatusDescription);
                        break;
                    }

                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > current.Relay.MaxMessageBytes)
                        throw new InvalidOperationException("Relay request exceeded the configured maximum message size.");
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close) break;

                RelayRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<RelayRequest>(ms.ToArray());
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex,
                        "Ignored malformed Relay request: device={DeviceId}; agentConnection={ConnectionId}; exceptionType={ExceptionType}",
                        deviceId,
                        connectionId,
                        ex.GetType().Name);
                    continue;
                }

                if (request is null) continue;
                if (!scheduler.TryQueue(request))
                {
                    logger.LogWarning(
                        "Ignored duplicate or shutdown Relay request: device={DeviceId}; agentConnection={ConnectionId}; session={SessionId}; relayRequestId={RelayRequestId}; operation={OperationId}; inFlight={InFlightCount}",
                        deviceId,
                        connectionId,
                        request.SessionId,
                        request.Id,
                        request.OperationId ?? request.Id,
                        scheduler.InFlightCount);
                }
            }

            lock (failureGate)
            {
                if (transportFailure is not null)
                    throw new IOException("Relay WebSocket response transport failed.", transportFailure);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException ex) when (connectionCts.IsCancellationRequested)
        {
            lock (failureGate)
            {
                if (transportFailure is not null)
                {
                    disconnectException = transportFailure;
                    throw new IOException("Relay WebSocket response transport failed.", transportFailure);
                }
            }
            disconnectException = ex;
            throw;
        }
        catch (Exception ex)
        {
            disconnectException = ex;
            throw;
        }
        finally
        {
            connectionCts.Cancel();
            await scheduler.DrainAsync();
            var disconnectedAt = DateTimeOffset.UtcNow;
            logger.LogWarning(
                "Disconnected from MateMCP Relay: device={DeviceId}; agentConnection={ConnectionId}; connectedAt={ConnectedAt:O}; disconnectedAt={DisconnectedAt:O}; lifetimeMs={LifetimeMs:F0}; socketState={SocketState}; closeStatus={CloseStatus}; closeReason={CloseReason}; exceptionType={ExceptionType}; exceptionMessage={ExceptionMessage}; reconnectAttempt={ReconnectAttempt}",
                deviceId,
                connectionId,
                connectedAt,
                disconnectedAt,
                (disconnectedAt - connectedAt).TotalMilliseconds,
                socket.State,
                closeStatus?.ToString() ?? socket.CloseStatus?.ToString() ?? "none",
                closeReason ?? SafeReason(socket.CloseStatusDescription) ?? "none",
                disconnectException?.GetType().Name ?? "none",
                disconnectException?.Message ?? "none",
                reconnectAttempt);
        }
    }

    private async Task<RelayResponse> ForwardAsync(RelayRequest request, Configuration.MateOptions current, CancellationToken ct)
    {
        try
        {
            using var message = new HttpRequestMessage(new HttpMethod(request.Method), $"http://127.0.0.1:{current.Port}{request.Path}");
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localAccess.Token);

            if (request.BodyBase64 is not null)
                message.Content = new ByteArrayContent(Convert.FromBase64String(request.BodyBase64));

            foreach (var h in request.Headers)
            {
                if (string.Equals(h.Key, "Mcp-Session-Id", StringComparison.OrdinalIgnoreCase) ||
                    AgentRequestContextAuthenticator.IsReservedHeader(h.Key))
                    continue;

                if (message.Headers.TryAddWithoutValidation(h.Key, h.Value))
                    continue;

                message.Content ??= new ByteArrayContent([]);
                message.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }

            requestContextAuthenticator.AddHeaders(
                message,
                request.ClientKey ?? "legacy-relay",
                request.ClientName ?? "Legacy Relay client",
                request.SessionId,
                request.Id,
                request.OperationId ?? request.Id,
                request.HasVerifiedGrant);

            using var upstream = await _http.SendAsync(message, HttpCompletionOption.ResponseContentRead, ct);
            var body = await upstream.Content.ReadAsByteArrayAsync(ct);
            var headers = upstream.Headers.Concat(upstream.Content.Headers).ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            headers.Remove(ActivityProjectHeader);
            var activityProject = ResolveActivityProject(request.BodyBase64, projects);
            if (!string.IsNullOrWhiteSpace(activityProject))
                headers[ActivityProjectHeader] = [activityProject];
            return new RelayResponse(request.Id, (int)upstream.StatusCode, headers, body.Length == 0 ? null : Convert.ToBase64String(body), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new RelayResponse(request.Id, 502, new(), null, ex.Message);
        }
    }

    internal static string? ResolveActivityProject(string? bodyBase64, ProjectRegistry projects)
    {
        if (string.IsNullOrWhiteSpace(bodyBase64)) return null;

        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(bodyBase64));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("method", out var method) ||
                method.ValueKind != JsonValueKind.String ||
                !string.Equals(method.GetString(), "tools/call", StringComparison.Ordinal) ||
                !root.TryGetProperty("params", out var parameters) ||
                parameters.ValueKind != JsonValueKind.Object ||
                !parameters.TryGetProperty("arguments", out var arguments) ||
                arguments.ValueKind != JsonValueKind.Object ||
                !arguments.TryGetProperty("project", out var projectProperty) ||
                projectProperty.ValueKind != JsonValueKind.String)
                return null;

            var requested = projectProperty.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(requested)) return null;
            return projects.Get(requested).Name;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? SafeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        var safe = reason.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return safe.Length <= 160 ? safe : safe[..160];
    }
}