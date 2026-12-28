using MateMCP.Api;
using MateMCP.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MateMCP.Api.Tests;

public sealed class RuntimeLimitPolicyTests
{
    [Fact]
    public void Operational_limits_inherit_and_reject_unsafe_values()
    {
        var system = new AgentRuntimeLimitPolicy { ScopeKey = "system", Scope = "system", ShellIdleTimeoutSeconds = 1200, ShellMaxOutputChars = 100000 };
        var agent = new AgentRuntimeLimitPolicy { ScopeKey = "agent:test", Scope = "agent", ShellMaxLifetimeSeconds = 7200, InteractiveLeaseIdleSeconds = 600 };
        var result = RuntimeLimitPolicyResolver.Resolve(system, agent, [], 1);
        Assert.Equal(new AgentOperationalLimits(1200, 7200, 100000, 65536, 600), result.Operational);
        Assert.True(RuntimeLimitPolicyValidation.HasValues(agent));
        agent.InteractiveLeaseIdleSeconds = 1801;
        Assert.Single(RuntimeLimitPolicyValidation.ValidateOperational(agent));
    }

    [Fact]
    public void Resolver_applies_client_then_agent_then_system_precedence()
    {
        var system = new AgentRuntimeLimitPolicy
        {
            ScopeKey = "system", Scope = "system",
            MaxConcurrentRequests = 16, MaxPendingRequests = 64,
            RequestsPerMinute = 300, MaxShellSessions = 8,
            MaxConcurrentRequestsPerClient = 8, MaxPendingRequestsPerClient = 32,
            RequestsPerMinutePerClient = 120, MaxShellSessionsPerClient = 4
        };
        var agent = new AgentRuntimeLimitPolicy
        {
            ScopeKey = "agent:device", Scope = "agent",
            MaxConcurrentRequests = 12, MaxPendingRequestsPerClient = 24,
            RequestsPerMinutePerClient = 90
        };
        var client = new AgentRuntimeLimitPolicy
        {
            ScopeKey = "client:device:mcp_chatgpt", Scope = "client",
            ClientKey = "mcp_chatgpt", MaxConcurrentRequests = 3, RequestsPerMinute = 40
        };

        var result = RuntimeLimitPolicyResolver.Resolve(system, agent, [client], 42);

        Assert.Equal(42, result.Version);
        Assert.Equal(new RuntimeLimitValues(12, 64, 300, 8), result.Agent);
        Assert.Equal(new RuntimeLimitValues(8, 24, 90, 4), result.ClientDefaults);
        Assert.Equal(new RuntimeLimitValues(3, 24, 40, 4), result.Clients["mcp_chatgpt"]);
    }

    [Fact]
    public void Resolver_uses_safe_defaults_when_no_policy_exists()
    {
        var result = RuntimeLimitPolicyResolver.Resolve(null, null, [], 0);
        Assert.Equal(RuntimeLimitPolicyResolver.DefaultAgent, result.Agent);
        Assert.Equal(RuntimeLimitPolicyResolver.DefaultClient, result.ClientDefaults);
        Assert.Empty(result.Clients);
    }

    [Fact]
    public void System_policy_requires_all_values_and_enforces_bounds()
    {
        var policy = new AgentRuntimeLimitPolicy { ScopeKey = "system", Scope = "system" };
        Assert.Equal(8, RuntimeLimitPolicyValidation.ValidateSystem(policy).Count);

        policy.MaxConcurrentRequests = 65;
        policy.MaxPendingRequests = 0;
        policy.RequestsPerMinute = 10_001;
        policy.MaxShellSessions = 0;
        policy.MaxConcurrentRequestsPerClient = 65;
        policy.MaxPendingRequestsPerClient = 0;
        policy.RequestsPerMinutePerClient = 10_001;
        policy.MaxShellSessionsPerClient = 0;
        Assert.Equal(8, RuntimeLimitPolicyValidation.ValidateSystem(policy).Count);
    }

    [Fact]
    public async Task Sqlite_schema_upgrade_creates_runtime_policy_table_on_an_existing_database()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseSqlite("Data Source=:memory:").Options;
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.OpenConnectionAsync();

        await DatabaseSchemaUpgrade.EnsureRuntimeLimitPoliciesAsync(db, "sqlite");
        await DatabaseSchemaUpgrade.EnsureRuntimeLimitPoliciesAsync(db, "sqlite");
        db.AgentRuntimeLimitPolicies.Add(new AgentRuntimeLimitPolicy
        {
            ScopeKey = "system", Scope = "system",
            MaxConcurrentRequests = 16, MaxPendingRequests = 64,
            RequestsPerMinute = 300, MaxShellSessions = 8
        });
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.AgentRuntimeLimitPolicies.CountAsync());
        db.AgentRuntimeClients.Add(new AgentRuntimeClient
        {
            AgentDeviceId = Guid.NewGuid(),
            ClientKey = "mcp_chatgpt",
            ClientName = "ChatGPT",
            FirstSeenAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.AgentRuntimeClients.CountAsync());
    }
}