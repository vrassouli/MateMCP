using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace MateMCP.Relay;

public enum AgentPresenceState
{
    Online,
    Reconnecting
}

public sealed class AgentRegistry
{
    private readonly ILogger<AgentRegistry> _logger;
    private readonly RelayInstanceIdentity _instanceIdentity;
    private readonly TimeSpan _reconnectGrace;
    private readonly int _maxPendingRequestsPerAgent;
    private RelayRuntimeLimitsSnapshot _runtimeLimits;
    private readonly ConcurrentDictionary<string, AgentSession> _agents = new(StringComparer.OrdinalIgnoreCase);

    public AgentRegistry(ILogger<AgentRegistry> logger, RelayInstanceIdentity instanceIdentity, IOptions<RelayOptions> options)
    {
        _logger = logger;
        _instanceIdentity = instanceIdentity;
        _reconnectGrace = TimeSpan.FromSeconds(Math.Clamp(options.Value.AgentReconnectGraceSeconds, 0, 300));
        _maxPendingRequestsPerAgent = Math.Clamp(options.Value.MaxPendingRequestsPerAgent, 1, 4096);
        var fallbackAgent = new RelayRuntimeLimitValues(16, _maxPendingRequestsPerAgent, 300, 8);
        var fallbackClient = new RelayRuntimeLimitValues(8, 32, 120, 4);
        _runtimeLimits = new RelayRuntimeLimitsSnapshot(-1,
            new RelayAgentRuntimeLimits(fallbackAgent, fallbackClient, new Dictionary<string, RelayRuntimeLimitValues>(StringComparer.Ordinal)),
            new Dictionary<string, RelayAgentRuntimeLimits>(StringComparer.OrdinalIgnoreCase));
    }

    public long RuntimeLimitsVersion => Volatile.Read(ref _runtimeLimits).Version;

    public bool ApplyRuntimeLimits(RelayRuntimeLimitsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var current = Volatile.Read(ref _runtimeLimits);
        if (snapshot.Version <= current.Version) return false;
        Interlocked.Exchange(ref _runtimeLimits, snapshot);
        foreach (var session in _agents.Values)
        {
            lock (session.Gate)
            {
                if (session.Connection is null) continue;
                var effective = ResolveRuntimeLimits(session.DeviceId);
                session.Connection.UpdateLimits(
                    effective.Agent.MaxPendingRequests,
                    effective.ClientDefaults.MaxPendingRequests,
                    effective.Clients.ToDictionary(x => x.Key, x => x.Value.MaxPendingRequests, StringComparer.Ordinal));
            }
        }
        return true;
    }

    internal RelayAgentRuntimeLimits ResolveRuntimeLimits(string deviceId)
    {
        var current = Volatile.Read(ref _runtimeLimits);
        return current.Agents.TryGetValue(deviceId, out var agent) ? agent : current.Defaults;
    }
    public int Count => _agents.Count;

    public int TotalPendingRequestCount
    {
        get
        {
            var total = 0;
            foreach (var session in _agents.Values)
            {
                lock (session.Gate)
                    total += session.Connection?.PendingRequestCount ?? 0;
            }
            return total;
        }
    }

    public int BeginShutdownDrain()
    {
        var draining = 0;
        foreach (var session in _agents.Values)
        {
            lock (session.Gate)
            {
                if (session.Connection is null) continue;
                session.Connection.BeginDrain();
                draining++;
            }
        }
        return draining;
    }

    public int AbortConnectionsForShutdown()
    {
        var connections = new List<AgentConnection>();
        foreach (var session in _agents.Values)
        {
            lock (session.Gate)
            {
                if (session.Connection is not null)
                    connections.Add(session.Connection);
            }
        }

        foreach (var connection in connections)
        {
            connection.Disconnect();
            try { connection.Socket.Abort(); }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Relay shutdown could not abort Agent socket: device={DeviceId}; connection={ConnectionId}",
                    connection.DeviceId,
                    connection.ConnectionId);
            }
        }

        return connections.Count;
    }

    public bool TryRegister(string deviceId, WebSocket socket, string? requestedConnectionId, CancellationToken connectionLifetime, out AgentConnection connection)
    {
        var runtimeLimits = ResolveRuntimeLimits(deviceId);
        connection = new AgentConnection(
            deviceId,
            socket,
            NormalizeConnectionId(requestedConnectionId),
            connectionLifetime,
            runtimeLimits.Agent.MaxPendingRequests,
            _logger,
            runtimeLimits.ClientDefaults.MaxPendingRequests,
            runtimeLimits.Clients.ToDictionary(x => x.Key, x => x.Value.MaxPendingRequests, StringComparer.Ordinal));

        while (true)
        {
            var session = _agents.GetOrAdd(deviceId, static id => new AgentSession(id));
            AgentConnection? existing;
            bool resumed;

            lock (session.Gate)
            {
                if (!_agents.TryGetValue(deviceId, out var currentSession) || !ReferenceEquals(currentSession, session))
                    continue;

                existing = session.Connection;
                resumed = session.State == AgentPresenceState.Reconnecting;
                session.Connection = connection;
                session.State = AgentPresenceState.Online;
                session.LastDisconnectedAt = null;
                session.ReconnectUntil = null;
            }

            if (existing is not null && !ReferenceEquals(existing, connection))
            {
                _logger.LogWarning(
                    "Relay registry replaced Agent connection: device={DeviceId}; oldConnection={OldConnectionId}; newConnection={NewConnectionId}; oldState={OldState}; instance={RelayInstanceId}; registryCount={RegistryCount}",
                    deviceId, existing.ConnectionId, connection.ConnectionId, existing.Socket.State, _instanceIdentity.InstanceId, _agents.Count);

                existing.Disconnect();
                try { existing.Socket.Abort(); }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex,
                        "Relay registry could not abort replaced Agent socket: device={DeviceId}; connection={ConnectionId}",
                        deviceId, existing.ConnectionId);
                }
            }
            else if (resumed)
            {
                _logger.LogInformation(
                    "Relay registry rebound reconnecting Agent: device={DeviceId}; connection={ConnectionId}; instance={RelayInstanceId}; registryCount={RegistryCount}",
                    deviceId, connection.ConnectionId, _instanceIdentity.InstanceId, _agents.Count);
            }
            else
            {
                _logger.LogInformation(
                    "Relay registry registered Agent: device={DeviceId}; connection={ConnectionId}; instance={RelayInstanceId}; registryCount={RegistryCount}",
                    deviceId, connection.ConnectionId, _instanceIdentity.InstanceId, _agents.Count);
            }

            return true;
        }
    }

    public bool TryGet(string deviceId, out AgentConnection connection)
    {
        connection = null!;
        if (!_agents.TryGetValue(deviceId, out var session)) return false;

        lock (session.Gate)
        {
            if (session.State != AgentPresenceState.Online || session.Connection is null)
                return false;

            connection = session.Connection;
            return true;
        }
    }

    public async Task<AgentConnection?> WaitForOnlineAsync(
        string deviceId,
        string previousConnectionId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero) return null;
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (!cancellationToken.IsCancellationRequested)
        {
            if (TryGet(deviceId, out var current) &&
                !string.Equals(current.ConnectionId, previousConnectionId, StringComparison.Ordinal))
                return current;

            var now = DateTimeOffset.UtcNow;
            if (now >= deadline) return null;

            var snapshot = Snapshot(deviceId);
            if (snapshot.State is null) return null;
            if (snapshot.State == AgentPresenceState.Reconnecting && snapshot.ReconnectUntil is not null && snapshot.ReconnectUntil <= now)
                return null;

            var delay = deadline - now;
            if (delay > TimeSpan.FromMilliseconds(100)) delay = TimeSpan.FromMilliseconds(100);
            await Task.Delay(delay, cancellationToken);
        }

        return null;
    }

    public bool Remove(string deviceId, AgentConnection connection)
    {
        if (!_agents.TryGetValue(deviceId, out var session))
        {
            LogStaleRemoval(deviceId, connection, null);
            return false;
        }

        DateTimeOffset disconnectedAt;
        DateTimeOffset reconnectUntil;

        lock (session.Gate)
        {
            if (!_agents.TryGetValue(deviceId, out var currentSession) ||
                !ReferenceEquals(currentSession, session) ||
                !ReferenceEquals(session.Connection, connection))
            {
                LogStaleRemoval(deviceId, connection, session.Connection);
                return false;
            }

            connection.Disconnect();
            disconnectedAt = DateTimeOffset.UtcNow;
            var graceSeconds = ResolveRuntimeLimits(deviceId).Operational?.AgentReconnectGraceSeconds;
            reconnectUntil = disconnectedAt + (graceSeconds.HasValue ? TimeSpan.FromSeconds(graceSeconds.Value) : _reconnectGrace);
            session.Connection = null;
            session.State = AgentPresenceState.Reconnecting;
            session.LastDisconnectedAt = disconnectedAt;
            session.ReconnectUntil = reconnectUntil;
        }

        _logger.LogWarning(
            "Relay registry entered reconnect grace: device={DeviceId}; connection={ConnectionId}; disconnectedAt={DisconnectedAt:O}; reconnectUntil={ReconnectUntil:O}; graceMs={ReconnectGraceMs:F0}; instance={RelayInstanceId}; registryCount={RegistryCount}",
            deviceId, connection.ConnectionId, disconnectedAt, reconnectUntil, (reconnectUntil - disconnectedAt).TotalMilliseconds, _instanceIdentity.InstanceId, _agents.Count);
        return true;
    }

    public IReadOnlyList<ExpiredAgentPresence> ExpireReconnects(DateTimeOffset now)
    {
        var expired = new List<ExpiredAgentPresence>();

        foreach (var pair in _agents)
        {
            var session = pair.Value;
            ExpiredAgentPresence? expiration = null;

            lock (session.Gate)
            {
                if (session.State != AgentPresenceState.Reconnecting ||
                    session.Connection is not null ||
                    session.ReconnectUntil is null ||
                    session.ReconnectUntil > now ||
                    session.LastDisconnectedAt is null)
                {
                    continue;
                }

                if (!_agents.TryRemove(new KeyValuePair<string, AgentSession>(pair.Key, session)))
                    continue;

                expiration = new ExpiredAgentPresence(pair.Key, session.LastDisconnectedAt.Value, session.ReconnectUntil.Value);
            }

            if (expiration is not null)
            {
                expired.Add(expiration);
                _logger.LogWarning(
                    "Relay registry reconnect lease expired: device={DeviceId}; disconnectedAt={DisconnectedAt:O}; reconnectUntil={ReconnectUntil:O}; expiredAt={ExpiredAt:O}; instance={RelayInstanceId}; registryCount={RegistryCount}",
                    expiration.DeviceId, expiration.LastDisconnectedAt, expiration.ReconnectUntil, now, _instanceIdentity.InstanceId, _agents.Count);
            }
        }

        return expired;
    }

    public RelayRegistrySnapshot Snapshot(string deviceId)
    {
        if (!_agents.TryGetValue(deviceId, out var session))
            return new RelayRegistrySnapshot(_agents.Count, null, null, null, null, null, null, null, null);

        lock (session.Gate)
        {
            return new RelayRegistrySnapshot(
                _agents.Count,
                session.Connection?.ConnectionId,
                session.Connection?.ConnectedAt,
                session.Connection?.Socket.State,
                session.State,
                session.LastDisconnectedAt,
                session.ReconnectUntil,
                session.Connection?.PendingRequestCount,
                session.Connection?.PendingRequestCapacity);
        }
    }

    private void LogStaleRemoval(string deviceId, AgentConnection stale, AgentConnection? current)
    {
        _logger.LogInformation(
            "Relay registry ignored stale Agent removal: device={DeviceId}; staleConnection={StaleConnectionId}; currentConnection={CurrentConnectionId}; staleWasCurrent={StaleWasCurrent}; instance={RelayInstanceId}; registryCount={RegistryCount}",
            deviceId, stale.ConnectionId, current?.ConnectionId ?? "none", false, _instanceIdentity.InstanceId, _agents.Count);
    }

    private static string NormalizeConnectionId(string? requestedConnectionId)
    {
        if (Guid.TryParseExact(requestedConnectionId, "N", out var parsed))
            return parsed.ToString("N");
        return Guid.NewGuid().ToString("N");
    }

    private sealed class AgentSession(string deviceId)
    {
        public object Gate { get; } = new();
        public string DeviceId { get; } = deviceId;
        public AgentConnection? Connection { get; set; }
        public AgentPresenceState State { get; set; } = AgentPresenceState.Reconnecting;
        public DateTimeOffset? LastDisconnectedAt { get; set; }
        public DateTimeOffset? ReconnectUntil { get; set; }
    }
}

public sealed record RelayRegistrySnapshot(
    int RegistryCount,
    string? CurrentConnectionId,
    DateTimeOffset? ConnectedAt,
    WebSocketState? SocketState,
    AgentPresenceState? State,
    DateTimeOffset? LastDisconnectedAt,
    DateTimeOffset? ReconnectUntil,
    int? PendingRequests,
    int? PendingCapacity)
{
    public bool IsReconnectGraceActive(DateTimeOffset now)
        => State == AgentPresenceState.Reconnecting && ReconnectUntil is not null && ReconnectUntil > now;
}

public sealed record ExpiredAgentPresence(string DeviceId, DateTimeOffset LastDisconnectedAt, DateTimeOffset ReconnectUntil);

public sealed class AgentConnection : IDisposable
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RelayResponse>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _transportLifetime;
    private int _maxPendingRequests;
    private int _defaultMaxPendingRequestsPerClient;
    private readonly ConcurrentDictionary<string, int> _clientPendingLimits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ClientAdmissionCounter> _clientAdmissions = new(StringComparer.Ordinal);
    private readonly ILogger? _logger;
    private int _admittedRequests;
    private int _draining;
    private int _disposed;

    public AgentConnection(
        string deviceId,
        WebSocket socket,
        string connectionId,
        CancellationToken connectionLifetime = default,
        int maxPendingRequests = 32,
        ILogger? logger = null,
        int? maxPendingRequestsPerClient = null,
        IReadOnlyDictionary<string, int>? clientPendingLimits = null)
    {
        DeviceId = deviceId;
        Socket = socket;
        ConnectionId = connectionId;
        ConnectedAt = DateTimeOffset.UtcNow;
        _transportLifetime = CancellationTokenSource.CreateLinkedTokenSource(connectionLifetime);
        _maxPendingRequests = Math.Clamp(maxPendingRequests, 1, 4096);
_defaultMaxPendingRequestsPerClient = Math.Clamp(maxPendingRequestsPerClient ?? maxPendingRequests, 1, 4096);
if (clientPendingLimits is not null) foreach (var pair in clientPendingLimits) _clientPendingLimits[pair.Key] = Math.Clamp(pair.Value, 1, 4096);
_logger = logger;
    }

    public string DeviceId { get; }
    public WebSocket Socket { get; }
    public string ConnectionId { get; }
    public DateTimeOffset ConnectedAt { get; }
    public int PendingRequestCount => Volatile.Read(ref _admittedRequests);
    public int PendingRequestCapacity => Volatile.Read(ref _maxPendingRequests);
    public bool IsDraining => Volatile.Read(ref _draining) != 0;

    public void UpdateLimits(int maxPendingRequests, int defaultMaxPendingRequestsPerClient, IReadOnlyDictionary<string, int> clientPendingLimits)
    {
        Volatile.Write(ref _maxPendingRequests, Math.Clamp(maxPendingRequests, 1, 4096));
        Volatile.Write(ref _defaultMaxPendingRequestsPerClient, Math.Clamp(defaultMaxPendingRequestsPerClient, 1, 4096));
        _clientPendingLimits.Clear();
        foreach (var pair in clientPendingLimits)
            _clientPendingLimits[pair.Key] = Math.Clamp(pair.Value, 1, 4096);
    }
    public bool BeginDrain() => Interlocked.Exchange(ref _draining, 1) == 0;

    public async Task<RelayResponse> SendAsync(RelayRequest request, TimeSpan timeout, CancellationToken requestCancellation)
    {
        if (IsDraining) return DrainingResponse(request);

        var clientKey = string.IsNullOrWhiteSpace(request.ClientKey) ? "unknown" : request.ClientKey;
        var clientCounter = _clientAdmissions.GetOrAdd(clientKey, static _ => new ClientAdmissionCounter());
        var clientAdmitted = Interlocked.Increment(ref clientCounter.Count);
        var admitted = Interlocked.Increment(ref _admittedRequests);
        if (IsDraining)
        {
            Interlocked.Decrement(ref clientCounter.Count);
            Interlocked.Decrement(ref _admittedRequests);
            return DrainingResponse(request);
        }

        var agentCapacity = Volatile.Read(ref _maxPendingRequests);
        var clientCapacity = _clientPendingLimits.TryGetValue(clientKey, out var configuredClientCapacity)
            ? configuredClientCapacity
            : Volatile.Read(ref _defaultMaxPendingRequestsPerClient);
        if (admitted > agentCapacity)
        {
            Interlocked.Decrement(ref clientCounter.Count);
            Interlocked.Decrement(ref _admittedRequests);
            return BusyResponse(request, "agent_busy", PendingRequestCount, agentCapacity,
                Math.Max(0, Volatile.Read(ref clientCounter.Count)), clientCapacity);
        }
        if (clientAdmitted > clientCapacity)
        {
            Interlocked.Decrement(ref clientCounter.Count);
            Interlocked.Decrement(ref _admittedRequests);
            return BusyResponse(request, "client_busy", PendingRequestCount, agentCapacity,
                Math.Max(0, Volatile.Read(ref clientCounter.Count)), clientCapacity);
        }
        var completion = new TaskCompletionSource<RelayResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(request.Id, completion))
        {
            Interlocked.Decrement(ref clientCounter.Count);
            Interlocked.Decrement(ref _admittedRequests);
            throw new InvalidOperationException("Duplicate relay request id.");
        }

        try
        {
            await _sendLock.WaitAsync(requestCancellation);
            try
            {
                if (Socket.State != WebSocketState.Open)
                    throw new WebSocketException(WebSocketError.InvalidState, $"Agent socket is {Socket.State}.");

                var payload = JsonSerializer.SerializeToUtf8Bytes(request, RelayJsonContext.Default.RelayRequest);
                try
                {
                    await Socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, _transportLifetime.Token);
                }
                catch (OperationCanceledException ex) when (_transportLifetime.IsCancellationRequested && !requestCancellation.IsCancellationRequested)
                {
                    throw new AgentTransportLostException(DeviceId, ConnectionId, ex);
                }
            }
            finally
            {
                _sendLock.Release();
            }

            var response = await completion.Task.WaitAsync(timeout, requestCancellation);
            response.Headers["Mcp-Session-Id"] = [request.SessionId];
            return response;
        }
        finally
        {
            _pending.TryRemove(request.Id, out _);
            Interlocked.Decrement(ref clientCounter.Count);
            Interlocked.Decrement(ref _admittedRequests);
        }
    }

    private RelayResponse BusyResponse(
        RelayRequest request,
        string reason,
        int pending,
        int capacity,
        int clientPending,
        int clientCapacity)
    {
        _logger?.LogWarning(
            "Relay Agent backpressure rejected request: device={DeviceId}; connection={ConnectionId}; session={SessionId}; operation={OperationId}; relayRequestId={RelayRequestId}; scope={Scope}; pending={PendingRequests}; capacity={PendingCapacity}; clientPending={ClientPending}; clientCapacity={ClientCapacity}",
            DeviceId, ConnectionId, request.SessionId, request.OperationId ?? request.Id, request.Id,
            reason, pending, capacity, clientPending, clientCapacity);

        var body = FormattableString.Invariant(
            $"{{\"error\":\"{reason}\",\"pending\":{pending},\"capacity\":{capacity},\"clientPending\":{clientPending},\"clientCapacity\":{clientCapacity},\"retryAfterSeconds\":1}}");
        return new RelayResponse(
            request.Id,
            StatusCodes.Status429TooManyRequests,
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = ["application/json"],
                ["Retry-After"] = ["1"],
                ["X-MateMCP-Backpressure"] = [reason],
                ["X-MateMCP-Agent-Pending"] = [pending.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                ["X-MateMCP-Agent-Capacity"] = [capacity.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                ["X-MateMCP-Client-Pending"] = [clientPending.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                ["X-MateMCP-Client-Capacity"] = [clientCapacity.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                ["Mcp-Session-Id"] = [request.SessionId]
            },
            Convert.ToBase64String(Encoding.UTF8.GetBytes(body)),
            reason);
    }
    private RelayResponse DrainingResponse(RelayRequest request)
    {
        var pending = PendingRequestCount;
        _logger?.LogInformation(
            "Relay shutdown drain rejected new request: device={DeviceId}; connection={ConnectionId}; session={SessionId}; operation={OperationId}; relayRequestId={RelayRequestId}; pending={PendingRequests}",
            DeviceId,
            ConnectionId,
            request.SessionId,
            request.OperationId ?? request.Id,
            request.Id,
            pending);

        var body = FormattableString.Invariant($"{{\"error\":\"relay_draining\",\"pending\":{pending},\"retryAfterSeconds\":2}}");
        return new RelayResponse(
            request.Id,
            StatusCodes.Status503ServiceUnavailable,
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = ["application/json"],
                ["Retry-After"] = ["2"],
                ["X-MateMCP-Relay-State"] = ["draining"],
                ["Mcp-Session-Id"] = [request.SessionId]
            },
            Convert.ToBase64String(Encoding.UTF8.GetBytes(body)),
            "relay_draining");
    }

    public bool Complete(RelayResponse response)
        => _pending.TryGetValue(response.Id, out var completion) && completion.TrySetResult(response);

    public void Disconnect()
    {
        if (_transportLifetime.IsCancellationRequested) return;
        _transportLifetime.Cancel();
        var failure = new AgentTransportLostException(DeviceId, ConnectionId);
        foreach (var completion in _pending.Values)
            completion.TrySetException(failure);
    }

    private sealed class ClientAdmissionCounter { public int Count; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Disconnect();
        _transportLifetime.Dispose();
        _sendLock.Dispose();
    }
}

public sealed class AgentTransportLostException : IOException
{
    public AgentTransportLostException(string deviceId, string connectionId, Exception? innerException = null)
        : base($"Agent transport was lost for device '{deviceId}' connection '{connectionId}'.", innerException) { }
}

public sealed record RelayRequest(
    string Id,
    string Method,
    string Path,
    Dictionary<string, string[]> Headers,
    string? BodyBase64,
    string? OperationId = null,
    string? ClientKey = null,
    string? ClientName = null)
{
    public string SessionId { get; init; } = ResolveSessionId(Headers);
    public bool HasVerifiedGrant { get; init; }

    // Only authenticated OAuth grants and verified per-device API keys may opt into grant-scoped resource ownership.
    // Without a verified grant, a reserved marker supplied by the caller is normalized
    // like any other unsupported session identifier, never promoted to grant scope.
    internal static string ResolveSessionId(Dictionary<string, string[]> headers, bool hasVerifiedGrant = false)
    {
        if (headers.TryGetValue("Mcp-Session-Id", out var values))
        {
            var supplied = values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
            if (!string.IsNullOrWhiteSpace(supplied))
            {
                if (supplied.Length <= 128 &&
                    supplied.All(ch => ch is >= (char)0x21 and <= (char)0x7e) &&
                    (hasVerifiedGrant || !supplied.StartsWith("relay-stateless-", StringComparison.Ordinal)))
                    return supplied;

                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(supplied))).ToLowerInvariant();
            }
        }

        return (hasVerifiedGrant ? "relay-stateless-" : string.Empty) + Guid.NewGuid().ToString("N");
    }
}

public sealed record RelayResponse(string Id, int StatusCode, Dictionary<string, string[]> Headers, string? BodyBase64, string? Error);

[System.Text.Json.Serialization.JsonSerializable(typeof(RelayRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(RelayResponse))]
internal partial class RelayJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
