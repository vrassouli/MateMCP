namespace MateMCP.Agent.Configuration;

public sealed record RuntimeLimitValues(int MaxConcurrentRequests, int MaxPendingRequests, int RequestsPerMinute, int MaxShellSessions);
public sealed record AgentOperationalLimits(
    int ShellIdleTimeoutSeconds = 600,
    int ShellMaxLifetimeSeconds = 3600,
    int ShellMaxOutputChars = 500000,
    int ShellMaxInputChars = 65536,
    int InteractiveLeaseIdleSeconds = 300,
    int MaxMcpRequestBytes = 4194304,
    int RelayRequestTimeoutSeconds = 120,
    int AgentReconnectGraceSeconds = 20,
    int MaxCodeModeExecutions = 2,
    int MaxCodeModeParallelCalls = 4,
    int CodeModeTimeoutSeconds = 90);

public sealed record AgentRuntimeLimitsSnapshot(long Version, RuntimeLimitValues Agent, RuntimeLimitValues ClientDefaults, Dictionary<string, RuntimeLimitValues> Clients, AgentOperationalLimits? Operational = null);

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
        if (snapshot.Operational is { } operational &&
            (operational.ShellIdleTimeoutSeconds is < 1 or > 86400 ||
             operational.ShellMaxLifetimeSeconds is < 1 or > 604800 ||
             operational.ShellMaxOutputChars is < 4096 or > 2000000 ||
             operational.ShellMaxInputChars is < 1 or > 262144 ||
             operational.InteractiveLeaseIdleSeconds is < 60 or > 1800 ||
             operational.MaxMcpRequestBytes is < 65536 or > 4194304 ||
             operational.RelayRequestTimeoutSeconds is < 1 or > 600 ||
             operational.AgentReconnectGraceSeconds is < 0 or > 300 ||
             operational.MaxCodeModeExecutions is < 1 or > 2 ||
             operational.MaxCodeModeParallelCalls is < 1 or > 4 ||
             operational.CodeModeTimeoutSeconds is < 1 or > 90))
            throw new InvalidOperationException("Operational limits contain out-of-range values.");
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