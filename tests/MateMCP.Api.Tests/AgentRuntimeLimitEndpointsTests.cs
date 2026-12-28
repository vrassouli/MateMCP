using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MateMCP.Api;
using MateMCP.Api.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MateMCP.Api.Tests;

public sealed class AgentRuntimeLimitEndpointsTests
{
    [Fact]
    public async Task Agent_and_relay_endpoints_return_resolved_limits_and_require_their_own_credentials()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<ControlPlaneDbContext>(options => options.UseSqlite(connection));
        await using var app = builder.Build();
        AgentRuntimeLimitEndpoints.Map(app, "internal-test-key");
        await app.StartAsync();

        const string deviceToken = "runtime-limits-agent-token";
        var ownerId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new UserAccount
            {
                Id = ownerId,
                Email = "runtime-limits@example.test",
                NormalizedEmail = "RUNTIME-LIMITS@EXAMPLE.TEST",
                PasswordHash = "not-used"
            });
            db.Agents.Add(new AgentDevice
            {
                Id = agentId,
                PublicId = "agt_runtime_limits",
                OwnerId = ownerId,
                Name = "Runtime limits test",
                Platform = "test",
                CredentialHash = Hash(deviceToken)
            });
            db.AgentRuntimeLimitPolicies.AddRange(
                new AgentRuntimeLimitPolicy
                {
                    ScopeKey = "system", Scope = "system",
                    MaxConcurrentRequests = 16, MaxPendingRequests = 64,
                    RequestsPerMinute = 300, MaxShellSessions = 8,
                    MaxConcurrentRequestsPerClient = 8, MaxPendingRequestsPerClient = 32,
                    RequestsPerMinutePerClient = 120, MaxShellSessionsPerClient = 4
                },
                new AgentRuntimeLimitPolicy
                {
                    ScopeKey = $"agent:{agentId:N}", Scope = "agent", AgentDeviceId = agentId,
                    MaxConcurrentRequests = 12, MaxPendingRequests = 48
                },
                new AgentRuntimeLimitPolicy
                {
                    ScopeKey = $"client:{agentId:N}:mcp_chatgpt", Scope = "client",
                    AgentDeviceId = agentId, ClientKey = "mcp_chatgpt",
                    MaxConcurrentRequests = 3, RequestsPerMinute = 60
                });
            db.AuditEvents.Add(new AuditEvent
            {
                UserId = ownerId,
                EventType = "admin.runtime_limits.updated",
                Detail = "test",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        using var agentResponse = await client.GetAsync("/api/agents/agt_runtime_limits/runtime-limits");
        agentResponse.EnsureSuccessStatusCode();
        using var agentJson = JsonDocument.Parse(await agentResponse.Content.ReadAsStringAsync());
        var root = agentJson.RootElement;
        Assert.Equal(12, root.GetProperty("agent").GetProperty("maxConcurrentRequests").GetInt32());
        Assert.Equal(48, root.GetProperty("agent").GetProperty("maxPendingRequests").GetInt32());
        Assert.Equal(8, root.GetProperty("clientDefaults").GetProperty("maxConcurrentRequests").GetInt32());
        Assert.Equal(3, root.GetProperty("clients").GetProperty("mcp_chatgpt").GetProperty("maxConcurrentRequests").GetInt32());
        Assert.Equal(60, root.GetProperty("clients").GetProperty("mcp_chatgpt").GetProperty("requestsPerMinute").GetInt32());

        var version = root.GetProperty("version").GetInt64();
        using var futureAck = await client.PostAsync($"/api/agents/agt_runtime_limits/runtime-limits/applied?version={version + 1}", null);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, futureAck.StatusCode);
        using var agentAck = await client.PostAsync($"/api/agents/agt_runtime_limits/runtime-limits/applied?version={version}", null);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, agentAck.StatusCode);
        using var duplicateAck = await client.PostAsync($"/api/agents/agt_runtime_limits/runtime-limits/applied?version={version}", null);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, duplicateAck.StatusCode);

        client.DefaultRequestHeaders.Authorization = null;
        using var unauthorizedAck = await client.PostAsync($"/api/agents/agt_runtime_limits/runtime-limits/applied?version={version}", null);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthorizedAck.StatusCode);
        using var unauthorizedAgentResponse = await client.GetAsync("/api/agents/agt_runtime_limits/runtime-limits");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthorizedAgentResponse.StatusCode);

        client.DefaultRequestHeaders.Add("X-MateMCP-Internal-Key", "wrong-key");
        using var unauthorizedRelayResponse = await client.GetAsync("/internal/relay/runtime-limits");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthorizedRelayResponse.StatusCode);

        using var unauthorizedRelayAck = await client.PostAsync($"/internal/relay/runtime-limits/applied?version={version}", null);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthorizedRelayAck.StatusCode);
        client.DefaultRequestHeaders.Remove("X-MateMCP-Internal-Key");
        client.DefaultRequestHeaders.Add("X-MateMCP-Internal-Key", "internal-test-key");
        using var relayAck = await client.PostAsync($"/internal/relay/runtime-limits/applied?version={version}", null);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, relayAck.StatusCode);
        using var relayResponse = await client.GetAsync("/internal/relay/runtime-limits");
        relayResponse.EnsureSuccessStatusCode();
        using var relayJson = JsonDocument.Parse(await relayResponse.Content.ReadAsStringAsync());
        Assert.Equal(12, relayJson.RootElement.GetProperty("agents").GetProperty("agt_runtime_limits")
            .GetProperty("agent").GetProperty("maxConcurrentRequests").GetInt32());
        await using var verify = app.Services.CreateAsyncScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Equal(1, await verifyDb.AuditEvents.CountAsync(x => x.EventType == "admin.runtime_limits.agent_applied" && x.AgentDeviceId == agentId));
        Assert.Equal(1, await verifyDb.AuditEvents.CountAsync(x => x.EventType == "admin.runtime_limits.relay_applied" && x.AgentDeviceId == null));
        Assert.Equal(version, relayJson.RootElement.GetProperty("version").GetInt64());
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}