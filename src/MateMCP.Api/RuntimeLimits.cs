using MateMCP.Api.Data;

namespace MateMCP.Api;

public sealed record RuntimeLimitValues(
    int MaxConcurrentRequests,
    int MaxPendingRequests,
    int RequestsPerMinute,
    int MaxShellSessions);

public sealed record AgentRuntimeLimitsSnapshot(
    long Version,
    RuntimeLimitValues Agent,
    RuntimeLimitValues ClientDefaults,
    IReadOnlyDictionary<string, RuntimeLimitValues> Clients);

public sealed record RelayRuntimeLimitsSnapshot(
    long Version,
    AgentRuntimeLimitsSnapshot Defaults,
    IReadOnlyDictionary<string, AgentRuntimeLimitsSnapshot> Agents);

public static class RuntimeLimitPolicyResolver
{
    public static readonly RuntimeLimitValues DefaultAgent = new(16, 64, 300, 8);
    public static readonly RuntimeLimitValues DefaultClient = new(8, 32, 120, 4);

    public static AgentRuntimeLimitsSnapshot Resolve(
        AgentRuntimeLimitPolicy? system,
        AgentRuntimeLimitPolicy? agent,
        IEnumerable<AgentRuntimeLimitPolicy> clientPolicies,
        long version)
    {
        var agentDefaults = new RuntimeLimitValues(
            system?.MaxConcurrentRequests ?? DefaultAgent.MaxConcurrentRequests,
            system?.MaxPendingRequests ?? DefaultAgent.MaxPendingRequests,
            system?.RequestsPerMinute ?? DefaultAgent.RequestsPerMinute,
            system?.MaxShellSessions ?? DefaultAgent.MaxShellSessions);

        var clientDefaults = new RuntimeLimitValues(
            system?.MaxConcurrentRequestsPerClient ?? DefaultClient.MaxConcurrentRequests,
            system?.MaxPendingRequestsPerClient ?? DefaultClient.MaxPendingRequests,
            system?.RequestsPerMinutePerClient ?? DefaultClient.RequestsPerMinute,
            system?.MaxShellSessionsPerClient ?? DefaultClient.MaxShellSessions);

        if (agent is not null)
        {
            agentDefaults = new RuntimeLimitValues(
                agent.MaxConcurrentRequests ?? agentDefaults.MaxConcurrentRequests,
                agent.MaxPendingRequests ?? agentDefaults.MaxPendingRequests,
                agent.RequestsPerMinute ?? agentDefaults.RequestsPerMinute,
                agent.MaxShellSessions ?? agentDefaults.MaxShellSessions);

            clientDefaults = new RuntimeLimitValues(
                agent.MaxConcurrentRequestsPerClient ?? clientDefaults.MaxConcurrentRequests,
                agent.MaxPendingRequestsPerClient ?? clientDefaults.MaxPendingRequests,
                agent.RequestsPerMinutePerClient ?? clientDefaults.RequestsPerMinute,
                agent.MaxShellSessionsPerClient ?? clientDefaults.MaxShellSessions);
        }

        var clients = new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal);
        foreach (var policy in clientPolicies)
        {
            if (string.IsNullOrWhiteSpace(policy.ClientKey)) continue;
            clients[policy.ClientKey] = new RuntimeLimitValues(
                policy.MaxConcurrentRequests ?? clientDefaults.MaxConcurrentRequests,
                policy.MaxPendingRequests ?? clientDefaults.MaxPendingRequests,
                policy.RequestsPerMinute ?? clientDefaults.RequestsPerMinute,
                policy.MaxShellSessions ?? clientDefaults.MaxShellSessions);
        }

        return new AgentRuntimeLimitsSnapshot(version, agentDefaults, clientDefaults, clients);
    }
}

public static class RuntimeLimitPolicyValidation
{
    public static IReadOnlyList<string> Validate(
        int? maxConcurrentRequests,
        int? maxPendingRequests,
        int? requestsPerMinute,
        int? maxShellSessions,
        bool required)
    {
        var errors = new List<string>();
        ValidateRange(errors, "Maximum concurrent requests", maxConcurrentRequests, 1, 64, required);
        ValidateRange(errors, "Maximum pending requests", maxPendingRequests, 1, 4096, required);
        ValidateRange(errors, "Requests per minute", requestsPerMinute, 1, 10_000, required);
        ValidateRange(errors, "Maximum shell sessions", maxShellSessions, 1, 64, required);
        return errors;
    }

    public static IReadOnlyList<string> ValidateSystem(AgentRuntimeLimitPolicy policy)
    {
        var errors = Validate(policy.MaxConcurrentRequests, policy.MaxPendingRequests, policy.RequestsPerMinute, policy.MaxShellSessions, true).ToList();
        ValidateRange(errors, "Per-client concurrent requests", policy.MaxConcurrentRequestsPerClient, 1, 64, true);
        ValidateRange(errors, "Per-client pending requests", policy.MaxPendingRequestsPerClient, 1, 4096, true);
        ValidateRange(errors, "Per-client requests per minute", policy.RequestsPerMinutePerClient, 1, 10_000, true);
        ValidateRange(errors, "Per-client shell sessions", policy.MaxShellSessionsPerClient, 1, 64, true);
        return errors;
    }

    public static bool HasValues(AgentRuntimeLimitPolicy policy)
        => policy.MaxConcurrentRequests is not null ||
           policy.MaxPendingRequests is not null ||
           policy.RequestsPerMinute is not null ||
           policy.MaxShellSessions is not null ||
           policy.MaxConcurrentRequestsPerClient is not null ||
           policy.MaxPendingRequestsPerClient is not null ||
           policy.RequestsPerMinutePerClient is not null ||
           policy.MaxShellSessionsPerClient is not null;

    private static void ValidateRange(List<string> errors, string label, int? value, int min, int max, bool required)
    {
        if (value is null)
        {
            if (required) errors.Add($"{label} is required.");
            return;
        }

        if (value < min || value > max)
            errors.Add($"{label} must be between {min} and {max}.");
    }
}