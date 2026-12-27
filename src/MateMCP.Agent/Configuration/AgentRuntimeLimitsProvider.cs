namespace MateMCP.Agent.Configuration;

public sealed record RuntimeLimitValues(int MaxConcurrentRequests, int MaxPendingRequests, int RequestsPerMinute, int MaxShellSessions);
public sealed record AgentRuntimeLimitsSnapshot(long Version, RuntimeLimitValues Agent, RuntimeLimitValues ClientDefaults, Dictionary<string, RuntimeLimitValues> Clients);

public sealed class AgentRuntimeLimitsProvider
{
    public static readonly RuntimeLimitValues DefaultAgent = new(16, 64, 300, 8);
    public static readonly RuntimeLimitValues DefaultClient = new(8, 32, 120, 4);
    private AgentRuntimeLimitsSnapshot _current = new(-1, DefaultAgent, DefaultClient, new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal));
    public AgentRuntimeLimitsSnapshot Current => Volatile.Read(ref _current);
    public event Action<AgentRuntimeLimitsSnapshot>? Changed;

    public RuntimeLimitValues ForClient(string? clientKey)
    {
        var current = Current;
        return !string.IsNullOrWhiteSpace(clientKey) && current.Clients.TryGetValue(clientKey, out var value) ? value : current.ClientDefaults;
    }

    public bool Apply(AgentRuntimeLimitsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Validate(snapshot.Agent);
        Validate(snapshot.ClientDefaults);
        foreach (var pair in snapshot.Clients)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 128) throw new InvalidOperationException("Invalid client key in runtime limits.");
            Validate(pair.Value);
        }
        var current = Current;
        if (snapshot.Version <= current.Version) return false;
        var normalized = snapshot with { Clients = new Dictionary<string, RuntimeLimitValues>(snapshot.Clients, StringComparer.Ordinal) };
        Interlocked.Exchange(ref _current, normalized);
        Changed?.Invoke(normalized);
        return true;
    }

    private static void Validate(RuntimeLimitValues value)
    {
        if (value.MaxConcurrentRequests is < 1 or > 64 ||
            value.MaxPendingRequests is < 1 or > 4096 ||
            value.RequestsPerMinute is < 1 or > 10_000 ||
            value.MaxShellSessions is < 1 or > 64)
            throw new InvalidOperationException("Runtime limits contain out-of-range values.");
    }
}