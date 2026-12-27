using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace MateMCP.Relay;

public sealed record RelayRuntimeLimitValues(int MaxConcurrentRequests, int MaxPendingRequests, int RequestsPerMinute, int MaxShellSessions);
public sealed record RelayOperationalLimits(int MaxMcpRequestBytes = 4194304, int RelayRequestTimeoutSeconds = 120, int AgentReconnectGraceSeconds = 20);
public sealed record RelayAgentRuntimeLimits(RelayRuntimeLimitValues Agent, RelayRuntimeLimitValues ClientDefaults, Dictionary<string, RelayRuntimeLimitValues> Clients, RelayOperationalLimits? Operational = null);
public sealed record RelayRuntimeLimitsSnapshot(long Version, RelayAgentRuntimeLimits Defaults, Dictionary<string, RelayAgentRuntimeLimits> Agents);

public sealed class RelayRuntimeLimitsSyncService(
    IHttpClientFactory clients,
    IOptionsMonitor<RelayOptions> options,
    AgentRegistry registry,
    ILogger<RelayRuntimeLimitsSyncService> logger) : BackgroundService
{
    private long _acknowledgedVersion = -1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync(stoppingToken);
            try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            var current = options.CurrentValue;
            if (string.IsNullOrWhiteSpace(current.InternalApiKey)) return;
            using var client = clients.CreateClient("control-plane");
            if (client.BaseAddress is null) return;
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-MateMCP-" + "Internal-" + "Key", current.InternalApiKey);
            using var response = await client.GetAsync("internal/relay/runtime-limits", ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    logger.LogError("Relay runtime limits endpoint rejected the configured internal key: status={StatusCode}.", (int)response.StatusCode);
                return;
            }
            var snapshot = await response.Content.ReadFromJsonAsync<RelayRuntimeLimitsSnapshot>(Json, ct);
            if (snapshot is not null && registry.ApplyRuntimeLimits(snapshot))
                logger.LogInformation("Relay runtime limits synchronized: version={Version}; AgentOverrides={AgentCount}.", snapshot.Version, snapshot.Agents.Count);
            if (snapshot is not null && registry.RuntimeLimitsVersion == snapshot.Version &&
                _acknowledgedVersion != snapshot.Version)
            {
                using var ack = await client.PostAsync($"internal/relay/runtime-limits/applied?version={snapshot.Version}", null, ct);
                if (ack.IsSuccessStatusCode) _acknowledgedVersion = snapshot.Version;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            logger.LogDebug("Relay runtime limits refresh failed: exceptionType={ExceptionType}.", ex.GetType().Name);
        }
    }
}