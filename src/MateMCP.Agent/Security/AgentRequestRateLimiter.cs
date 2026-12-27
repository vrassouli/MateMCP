using MateMCP.Agent.Configuration;

namespace MateMCP.Agent.Security;

public sealed class AgentRequestRateLimiter(AgentRuntimeLimitsProvider limits)
{
    private readonly object _gate = new();
    private DateTimeOffset _agentWindowStartedAt;
    private int _agentCount;
    private const int MaxTrackedClients = 4096;
    private readonly Dictionary<string, ClientWindow> _clients = new(StringComparer.Ordinal);
    private int _requestsSincePrune;

    public bool TryAcquire(string clientKey, out TimeSpan retryAfter, out bool clientLimitExceeded)
    {
        var now = DateTimeOffset.UtcNow;
        var agentLimit = limits.Current.Agent.RequestsPerMinute;
        var clientLimit = limits.ForClient(clientKey).RequestsPerMinute;

        lock (_gate)
        {
            if ((++_requestsSincePrune & 255) == 0)
            {
                foreach (var staleKey in _clients
                    .Where(x => now - x.Value.WindowStartedAt >= TimeSpan.FromMinutes(2))
                    .Select(x => x.Key).ToArray())
                    _clients.Remove(staleKey);
            }
            if (_agentWindowStartedAt == default || now - _agentWindowStartedAt >= TimeSpan.FromMinutes(1))
            {
                _agentWindowStartedAt = now;
                _agentCount = 0;
            }

            if (!_clients.TryGetValue(clientKey, out var client))
            {
                if (_clients.Count >= MaxTrackedClients)
                {
                    retryAfter = TimeSpan.FromSeconds(60);
                    clientLimitExceeded = true;
                    return false;
                }

                client = new ClientWindow(now);
                _clients.Add(clientKey, client);
            }
            else if (now - client.WindowStartedAt >= TimeSpan.FromMinutes(1))
            {
                client.WindowStartedAt = now;
                client.Count = 0;
            }

            if (_agentCount >= agentLimit)
            {
                retryAfter = RetryAfter(_agentWindowStartedAt, now);
                clientLimitExceeded = false;
                return false;
            }

            if (client.Count >= clientLimit)
            {
                retryAfter = RetryAfter(client.WindowStartedAt, now);
                clientLimitExceeded = true;
                return false;
            }

            _agentCount++;
            client.Count++;
            retryAfter = TimeSpan.Zero;
            clientLimitExceeded = false;
            return true;
        }
    }

    private static TimeSpan RetryAfter(DateTimeOffset startedAt, DateTimeOffset now)
        => TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling((startedAt.AddMinutes(1) - now).TotalSeconds), 1, 60));

    private sealed class ClientWindow(DateTimeOffset startedAt)
    {
        public DateTimeOffset WindowStartedAt { get; set; } = startedAt;
        public int Count { get; set; }
    }
}