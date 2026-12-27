using MateMCP.Api.Data;

namespace MateMCP.Api;

public sealed record RuntimeLimitValues(
    int MaxConcurrentRequests,
    int MaxPendingRequests,
    int RequestsPerMinute,
    int MaxShellSessions);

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

public sealed record AgentRuntimeLimitsSnapshot(
    long Version,
    RuntimeLimitValues Agent,
    RuntimeLimitValues ClientDefaults,
    IReadOnlyDictionary<string, RuntimeLimitValues> Clients, AgentOperationalLimits? Operational = null);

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

        var operational = new AgentOperationalLimits(
            agent?.ShellIdleTimeoutSeconds ?? system?.ShellIdleTimeoutSeconds ?? 600,
            agent?.ShellMaxLifetimeSeconds ?? system?.ShellMaxLifetimeSeconds ?? 3600,
            agent?.ShellMaxOutputChars ?? system?.ShellMaxOutputChars ?? 500000,
            agent?.ShellMaxInputChars ?? system?.ShellMaxInputChars ?? 65536,
            agent?.InteractiveLeaseIdleSeconds ?? system?.InteractiveLeaseIdleSeconds ?? 300,
            agent?.MaxMcpRequestBytes ?? system?.MaxMcpRequestBytes ?? 4194304,
            agent?.RelayRequestTimeoutSeconds ?? system?.RelayRequestTimeoutSeconds ?? 120,
            agent?.AgentReconnectGraceSeconds ?? system?.AgentReconnectGraceSeconds ?? 20,
            agent?.MaxCodeModeExecutions ?? system?.MaxCodeModeExecutions ?? 2,
            agent?.MaxCodeModeParallelCalls ?? system?.MaxCodeModeParallelCalls ?? 4,
            agent?.CodeModeTimeoutSeconds ?? system?.CodeModeTimeoutSeconds ?? 90);
        return new AgentRuntimeLimitsSnapshot(version, agentDefaults, clientDefaults, clients, operational);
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
        errors.AddRange(ValidateOperational(policy));
        return errors;
    }

    public static IReadOnlyList<string> ValidateOperational(AgentRuntimeLimitPolicy policy)
    {
        var errors = new List<string>();
        ValidateRange(errors, "Shell idle timeout (seconds)", policy.ShellIdleTimeoutSeconds, 1, 86400, false);
        ValidateRange(errors, "Shell maximum lifetime (seconds)", policy.ShellMaxLifetimeSeconds, 1, 604800, false);
        ValidateRange(errors, "Shell output buffer (characters)", policy.ShellMaxOutputChars, 4096, 2000000, false);
        ValidateRange(errors, "Shell input limit (characters)", policy.ShellMaxInputChars, 1, 262144, false);
        ValidateRange(errors, "Browser / Computer Use lease idle (seconds)", policy.InteractiveLeaseIdleSeconds, 60, 1800, false);
        ValidateRange(errors, "MCP request body (bytes)", policy.MaxMcpRequestBytes, 65536, 4194304, false);
        ValidateRange(errors, "Relay request timeout (seconds)", policy.RelayRequestTimeoutSeconds, 1, 600, false);
        ValidateRange(errors, "Agent reconnect grace (seconds)", policy.AgentReconnectGraceSeconds, 0, 300, false);
        ValidateRange(errors, "Concurrent Code Mode executions", policy.MaxCodeModeExecutions, 1, 2, false);
        ValidateRange(errors, "Parallel calls per Code Mode batch", policy.MaxCodeModeParallelCalls, 1, 4, false);
        ValidateRange(errors, "Code Mode execution timeout (seconds)", policy.CodeModeTimeoutSeconds, 1, 90, false);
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
           policy.MaxShellSessionsPerClient is not null ||
           policy.ShellIdleTimeoutSeconds is not null ||
           policy.ShellMaxLifetimeSeconds is not null ||
           policy.ShellMaxOutputChars is not null ||
           policy.ShellMaxInputChars is not null ||
           policy.InteractiveLeaseIdleSeconds is not null ||
           policy.MaxMcpRequestBytes is not null ||
           policy.RelayRequestTimeoutSeconds is not null ||
           policy.AgentReconnectGraceSeconds is not null ||
           policy.MaxCodeModeExecutions is not null ||
           policy.MaxCodeModeParallelCalls is not null ||
           policy.CodeModeTimeoutSeconds is not null;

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