using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Security;
using Microsoft.Extensions.Options;

namespace MateMCP.Agent.Relay;

public sealed class AgentRuntimeLimitsSyncService(
    IOptionsMonitor<MateOptions> options,
    IHttpClientFactory clients,
    AgentCredentialStore credentials,
    AgentRuntimeLimitsProvider limits,
    ILogger<AgentRuntimeLimitsSyncService> logger) : BackgroundService
{
    private long _acknowledgedVersion = -1;
    private string? _acknowledgedDevice;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync(stoppingToken);
            try { await Task.Delay(PollInterval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var current = options.CurrentValue;
        var deviceId = current.Relay.DeviceId;
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(current.Relay.ControlPlaneUrl))
            return;

        try
        {
            var credential = await credentials.GetAsync(deviceId, ct);
            if (string.IsNullOrWhiteSpace(credential)) return;

            using var client = clients.CreateClient();
            client.BaseAddress = new Uri(current.Relay.ControlPlaneUrl.TrimEnd('/') + "/");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var response = await client.GetAsync($"api/agents/{Uri.EscapeDataString(deviceId)}/runtime-limits", ct);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    logger.LogWarning("Runtime limits refresh was rejected by the control plane: status={StatusCode}.", (int)response.StatusCode);
                return;
            }

            var snapshot = await response.Content.ReadFromJsonAsync<AgentRuntimeLimitsSnapshot>(Json, ct);
            if (snapshot is not null && limits.Apply(snapshot))
                logger.LogInformation(
                    "Agent runtime limits synchronized: version={Version}; agentConcurrency={AgentConcurrency}; clientOverrides={ClientOverrideCount}.",
                    snapshot.Version, snapshot.Agent.MaxConcurrentRequests, snapshot.Clients.Count);
            if (snapshot is not null && limits.Current.Version == snapshot.Version &&
                (_acknowledgedDevice != deviceId || _acknowledgedVersion != snapshot.Version))
            {
                using var ack = await client.PostAsync($"api/agents/{Uri.EscapeDataString(deviceId)}/runtime-limits/applied?version={snapshot.Version}", null, ct);
                if (ack.IsSuccessStatusCode)
                {
                    _acknowledgedDevice = deviceId;
                    _acknowledgedVersion = snapshot.Version;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException or InvalidOperationException)
        {
            logger.LogDebug("Runtime limits refresh failed: exceptionType={ExceptionType}.", ex.GetType().Name);
        }
    }
}