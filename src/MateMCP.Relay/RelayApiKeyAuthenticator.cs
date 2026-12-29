using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MateMCP.Relay;
using Microsoft.AspNetCore.Http;

namespace MateMCP.Relay;

public enum RelayApiKeyAuthenticationStatus
{
    NotProvided,
    Authenticated,
    Unauthorized,
    HttpsRequired,
    ServiceUnavailable
}

public sealed record RelayApiKeyAuthenticationOutcome(
    RelayApiKeyAuthenticationStatus Status,
    System.Security.Claims.ClaimsPrincipal? Principal = null,
    string? FailureReason = null);

public static class RelayApiKeyAuthenticator
{
    public static async Task<RelayApiKeyAuthenticationOutcome> AuthenticateAsync(
        HttpContext context,
        string? deviceId,
        IHttpClientFactory clients,
        RelayOptions options,
        CancellationToken cancellationToken)
    {
        if (!RelayApiKeyRequest.HasApiKey(context.Request))
            return new RelayApiKeyAuthenticationOutcome(RelayApiKeyAuthenticationStatus.NotProvided);

        if (string.IsNullOrWhiteSpace(deviceId))
            return Unauthorized("api_key_requires_device_endpoint");

        // The explicit API-key query parameter selects API-key authentication.
        // Some MCP clients also attach a Bearer header after OAuth discovery;
        // ignore that header and validate the API key as the sole credential.
        // The Relay never forwards Authorization to the Agent.

        if (!RelayApiKeyRequest.TryReadApiKey(context.Request, out var apiKey))
            return Unauthorized("invalid_api_key_parameter");

        if (!context.Request.IsHttps)
            return new RelayApiKeyAuthenticationOutcome(RelayApiKeyAuthenticationStatus.HttpsRequired, FailureReason: "https_required");

        try
        {
            using var client = clients.CreateClient("control-plane");
            using var request = new HttpRequestMessage(HttpMethod.Post, "internal/agents/api-key/authenticate")
            {
                Content = JsonContent.Create(new { agentId = deviceId, apiKey })
            };
            request.Headers.Add("X-MateMCP-Internal-Key", options.InternalApiKey);

            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return Unauthorized("invalid_api_key");
            if (!response.IsSuccessStatusCode)
                return new RelayApiKeyAuthenticationOutcome(RelayApiKeyAuthenticationStatus.ServiceUnavailable, FailureReason: "control_plane_unavailable");

            var authentication = await response.Content.ReadFromJsonAsync<RelayApiKeyAuthenticationResult>(cancellationToken: cancellationToken);
            if (authentication is null || !string.Equals(authentication.AgentId, deviceId, StringComparison.Ordinal))
                return Unauthorized("invalid_api_key");

            return new RelayApiKeyAuthenticationOutcome(
                RelayApiKeyAuthenticationStatus.Authenticated,
                RelayApiKeyRequest.CreatePrincipal(authentication));
        }
        catch (JsonException)
        {
            return new RelayApiKeyAuthenticationOutcome(RelayApiKeyAuthenticationStatus.ServiceUnavailable, FailureReason: "control_plane_invalid_response");
        }
        catch (HttpRequestException)
        {
            return new RelayApiKeyAuthenticationOutcome(RelayApiKeyAuthenticationStatus.ServiceUnavailable, FailureReason: "control_plane_unavailable");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RelayApiKeyAuthenticationOutcome(RelayApiKeyAuthenticationStatus.ServiceUnavailable, FailureReason: "control_plane_timeout");
        }
    }

    private static RelayApiKeyAuthenticationOutcome Unauthorized(string reason)
        => new(RelayApiKeyAuthenticationStatus.Unauthorized, FailureReason: reason);
}
