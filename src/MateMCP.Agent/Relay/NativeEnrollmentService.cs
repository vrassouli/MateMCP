using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging;

namespace MateMCP.Agent.Relay;

public sealed class NativeEnrollmentService(
    IOptionsMonitor<MateOptions> options,
    IHttpClientFactory clients,
    IAgentCredentialStore credentials,
    EnrollmentStateStore state,
    ILogger<NativeEnrollmentService> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateGate = new();
    private WebApplication? _callbackApp;
    private FlowState? _activeFlow;

    public async Task<NativeEnrollmentStartResult> StartAsync(CancellationToken ct)
    {
        await _lifecycleGate.WaitAsync(ct);
        WebApplication? callbackApp = null;
        try
        {
            await StopCurrentAsync();
            var current = options.CurrentValue;
            if (!current.Relay.Enabled)
                throw new InvalidOperationException("MateMCP Relay is disabled in the Agent configuration.");
            if (!Uri.TryCreate(current.Relay.ControlPlaneUrl, UriKind.Absolute, out var configuredControlPlane) ||
                !(configuredControlPlane.Scheme == Uri.UriSchemeHttps ||
                  configuredControlPlane.Scheme == Uri.UriSchemeHttp && configuredControlPlane.IsLoopback) ||
                !string.IsNullOrEmpty(configuredControlPlane.UserInfo) ||
                !string.IsNullOrEmpty(configuredControlPlane.Query) ||
                !string.IsNullOrEmpty(configuredControlPlane.Fragment))
                throw new InvalidOperationException("MateMCP Control Plane must use HTTPS.");

            string? recoverAgentId = null;
            if (!string.IsNullOrWhiteSpace(current.Relay.DeviceId))
            {
                var existingCredential = await credentials.GetAsync(current.Relay.DeviceId, ct);
                if (!string.IsNullOrWhiteSpace(existingCredential))
                    throw new InvalidOperationException("This Agent is already connected to a MateMCP account.");
                recoverAgentId = current.Relay.DeviceId;
            }

            state.EnableEnrollment();
            var flow = new FlowState(
                Base64Url(RandomNumberGenerator.GetBytes(32)),
                Base64Url(RandomNumberGenerator.GetBytes(32)),
                recoverAgentId,
                configuredControlPlane);
            var codeChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(flow.CodeVerifier)));

            callbackApp = await CreateCallbackHostAsync(flow, ct);
            var callbackAddress = callbackApp.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses.SingleOrDefault();
            if (!Uri.TryCreate(callbackAddress, UriKind.Absolute, out var listenerUri) || listenerUri is null || listenerUri.Port is < 1 or > 65535)
                throw new InvalidOperationException("MateMCP could not start a secure local sign-in callback.");

            var callbackUri = new UriBuilder(listenerUri)
            {
                Host = IPAddress.Loopback.ToString(),
                Path = "/devices/enrollment/callback"
            }.Uri;

            using var client = clients.CreateClient();
            client.BaseAddress = new Uri(configuredControlPlane.AbsoluteUri.TrimEnd('/') + "/");
            using var response = await client.PostAsJsonAsync("api/enrollment/native/start", new
            {
                name = Environment.MachineName,
                platform = GetPlatformDescription(),
                callbackUri = callbackUri.AbsoluteUri,
                codeChallenge,
                state = flow.State,
                recoverAgentId
            }, ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"MateMCP could not start device sign-in ({(int)response.StatusCode}).", null, response.StatusCode);

            var result = await response.Content.ReadFromJsonAsync<NativeEnrollmentStartResponse>(cancellationToken: ct)
                ?? throw new InvalidOperationException("MateMCP returned an invalid native sign-in response.");
            var now = DateTimeOffset.UtcNow;
            if (result.ExpiresAt <= now || result.ExpiresAt > now.AddMinutes(15))
                throw new InvalidOperationException("MateMCP returned an invalid sign-in expiration.");

            if (!Uri.TryCreate(result.AuthorizationUrl, UriKind.Absolute, out var authorizationUri) ||
                authorizationUri is null ||
                !(authorizationUri.Scheme == Uri.UriSchemeHttps || authorizationUri.Scheme == Uri.UriSchemeHttp && authorizationUri.IsLoopback) ||
                !string.Equals(authorizationUri.GetLeftPart(UriPartial.Authority), configuredControlPlane.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
                !IsValidAuthorizationUrl(authorizationUri, flow.State))
                throw new InvalidOperationException("MateMCP returned an invalid sign-in URL.");

            flow.ExpiresAt = result.ExpiresAt;
            lock (_stateGate)
            {
                _activeFlow = flow;
                _callbackApp = callbackApp;
            }
            _ = ExpireFlowAsync(flow);

            logger.LogInformation("Native sign-in started for local Agent. Recovery={RecoveryMode}.", recoverAgentId is not null);
            callbackApp = null;
            return new NativeEnrollmentStartResult(result.AuthorizationUrl, result.ExpiresAt);
        }
        catch
        {
            if (callbackApp is not null)
                await DisposeCallbackAppAsync(callbackApp);
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public NativeEnrollmentStatus GetStatus()
    {
        lock (_stateGate)
        {
            var flow = _activeFlow;
            var pending = flow is not null && !flow.Completed && flow.ExpiresAt > DateTimeOffset.UtcNow;
            return new NativeEnrollmentStatus(pending, pending ? flow!.ExpiresAt : null);
        }
    }

    public async Task CancelAsync(CancellationToken ct)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            bool hadActiveFlow;
            lock (_stateGate) hadActiveFlow = _activeFlow is not null;
            await StopCurrentAsync();
            if (hadActiveFlow) state.SuppressEnrollmentIfUnenrolled();
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task<WebApplication> CreateCallbackHostAsync(FlowState flow, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 8 * 1024);
        var app = builder.Build();
        app.MapPost("/devices/enrollment/callback", (Delegate)(Func<HttpContext, Task<IResult>>)(context => HandleCallbackAsync(context, flow)));
        await app.StartAsync(ct);
        return app;
    }

    private async Task<IResult> HandleCallbackAsync(HttpContext context, FlowState flow)
    {
        SetNoStore(context);
        if (context.Connection.RemoteIpAddress is not { } remoteAddress || !IPAddress.IsLoopback(remoteAddress))
            return Results.NotFound();

        var expectedOrigin = flow.ControlPlaneUri.GetLeftPart(UriPartial.Authority);
        if (!string.Equals(context.Request.Headers.Origin.ToString(), expectedOrigin, StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(CallbackErrorPage);
        if (!context.Request.HasFormContentType)
            return Results.BadRequest(CallbackErrorPage);

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var code = form["code"].ToString();
        var returnedState = form["state"].ToString();
        if (!IsBase64Url(code, 43, 43) || !IsBase64Url(returnedState, 43, 43))
            return Results.BadRequest(CallbackErrorPage);

        try
        {
            using var completionTimeout = CancellationTokenSource.CreateLinkedTokenSource(flow.ExpiryToken);
            completionTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            await CompleteAsync(flow, code, returnedState, completionTimeout.Token);
            context.Response.OnCompleted(() => StopFlowAsync(flow));
            return Results.Content(CallbackSuccessPage, "text/html; charset=utf-8");
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Native sign-in callback expired before completion.");
            return Results.Content(CallbackExpiredPage, "text/html; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Native sign-in token exchange failed with HTTP status {StatusCode}.", (int?)ex.StatusCode);
            return Results.Content(CallbackRetryPage, "text/html; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (JsonException)
        {
            logger.LogWarning("Native sign-in returned an invalid Control Plane response.");
            return Results.Content(CallbackRetryPage, "text/html; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            logger.LogWarning("Native sign-in token exchange timed out.");
            return Results.Content(CallbackRetryPage, "text/html; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            logger.LogWarning("Native sign-in callback was rejected.");
            return Results.Content(CallbackErrorPage, "text/html; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Native sign-in callback failed with {FailureType}.", ex.GetType().Name);
            return Results.Content(CallbackRetryPage, "text/html; charset=utf-8", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
    private async Task CompleteAsync(FlowState flow, string code, string returnedState, CancellationToken ct)
    {
        lock (_stateGate)
        {
            if (!ReferenceEquals(_activeFlow, flow) || flow.Completed || flow.Completing)
                throw new InvalidOperationException("This sign-in attempt is no longer active.");
            if (flow.ExpiresAt <= DateTimeOffset.UtcNow)
                throw new TimeoutException("Native sign-in expired.");
            if (!SecretEquals(flow.State, returnedState))
                throw new InvalidOperationException("Native sign-in state did not match.");
            flow.Completing = true;
        }

        try
        {
            using var client = clients.CreateClient();
            client.BaseAddress = new Uri(flow.ControlPlaneUri.AbsoluteUri.TrimEnd('/') + '/');
            using var response = await client.PostAsJsonAsync("api/enrollment/native/token", new
            {
                code,
                codeVerifier = flow.CodeVerifier,
                state = flow.State
            }, ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"MateMCP rejected the one-time sign-in code ({(int)response.StatusCode}).", null, response.StatusCode);

            var token = await response.Content.ReadFromJsonAsync<NativeEnrollmentTokenResponse>(cancellationToken: ct)
                ?? throw new InvalidOperationException("MateMCP returned an invalid Agent credential response.");
            if (!IsAgentId(token.AgentId) || !IsBase64Url(token.Credential, 64, 64) || string.IsNullOrWhiteSpace(token.AccountEmail))
                throw new InvalidOperationException("MateMCP returned an invalid Agent identity or credential.");
            if (flow.RecoverAgentId is not null && !string.Equals(token.AgentId, flow.RecoverAgentId, StringComparison.Ordinal))
                throw new InvalidOperationException("MateMCP recovery returned a different Agent identity.");

            await credentials.SaveAsync(token.AgentId, token.Credential, ct);
            try
            {
                state.MarkEnrolled(token.AgentId, token.AccountEmail);
            }
            catch
            {
                try { await credentials.DeleteAsync(token.AgentId, CancellationToken.None); }
                catch (Exception cleanupException)
                {
                    logger.LogWarning("Could not remove an Agent credential after local enrollment state failed ({FailureType}).", cleanupException.GetType().Name);
                }
                throw;
            }
            lock (_stateGate) flow.Completed = true;
            logger.LogInformation("Native sign-in completed for Agent {DeviceId}.", token.AgentId);
        }
        catch
        {
            lock (_stateGate) flow.Completing = false;
            throw;
        }
    }

    private async Task ExpireFlowAsync(FlowState flow)
    {
        try
        {
            var delay = flow.ExpiresAt - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, flow.ExpiryCancellation.Token);
            await StopFlowAsync(flow);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.LogWarning("Could not stop an expired native sign-in callback ({FailureType}).", ex.GetType().Name);
        }
        finally { flow.ExpiryCancellation.Dispose(); }
    }

    private async Task StopFlowAsync(FlowState flow)
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            lock (_stateGate)
            {
                if (!ReferenceEquals(_activeFlow, flow)) return;
            }
            await StopCurrentAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopCurrentAsync()
    {
        WebApplication? app;
        lock (_stateGate)
        {
            app = _callbackApp;
            _callbackApp = null;
            _activeFlow?.ExpiryCancellation.Cancel();
            _activeFlow = null;
        }
        if (app is not null)
            await DisposeCallbackAppAsync(app);
    }

    private static async Task DisposeCallbackAppAsync(WebApplication app)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await app.StopAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        finally { await app.DisposeAsync(); }
    }

    private static void SetNoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static bool IsValidAuthorizationUrl(Uri authorizationUri, string expectedState)
    {
        if (authorizationUri.AbsolutePath != "/native/authorize" || !string.IsNullOrEmpty(authorizationUri.Query))
            return false;

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in authorizationUri.Fragment.TrimStart('#').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0) return false;
            var key = Uri.UnescapeDataString(part[..separator]);
            var value = Uri.UnescapeDataString(part[(separator + 1)..]);
            if (!parameters.TryAdd(key, value)) return false;
        }

        return parameters.Count == 2 && parameters.TryGetValue("request", out var requestId) &&
               IsBase64Url(requestId, 43, 43) && parameters.TryGetValue("state", out var returnedState) &&
               SecretEquals(expectedState, returnedState);
    }
    private static bool IsAgentId(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length is > 4 and <= 64 && value.StartsWith("agt_", StringComparison.Ordinal) &&
           value[4..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool IsBase64Url(string? value, int minimumLength, int maximumLength)
        => !string.IsNullOrEmpty(value) && value.Length >= minimumLength && value.Length <= maximumLength &&
           value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool SecretEquals(string expected, string actual)
    {
        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(actual);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string GetPlatformDescription()
    {
        if (OperatingSystem.IsWindows()) return $"Windows {Environment.OSVersion.Version}";
        if (OperatingSystem.IsMacOS()) return $"macOS {Environment.OSVersion.Version}";
        if (OperatingSystem.IsLinux()) return $"Linux {Environment.OSVersion.Version}";
        return Environment.OSVersion.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAsync(CancellationToken.None);
    }

    private sealed class FlowState
    {
        public FlowState(string codeVerifier, string state, string? recoverAgentId, Uri controlPlaneUri)
        {
            CodeVerifier = codeVerifier;
            State = state;
            RecoverAgentId = recoverAgentId;
            ControlPlaneUri = controlPlaneUri;
            ExpiryCancellation = new CancellationTokenSource();
            ExpiryToken = ExpiryCancellation.Token;
        }

        public string CodeVerifier { get; }
        public string State { get; }
        public string? RecoverAgentId { get; }
        public Uri ControlPlaneUri { get; }
        public DateTimeOffset ExpiresAt { get; set; }
        public bool Completing { get; set; }
        public bool Completed { get; set; }
        public CancellationTokenSource ExpiryCancellation { get; }
        public CancellationToken ExpiryToken { get; }
    }

    private sealed record NativeEnrollmentStartResponse(string AuthorizationUrl, DateTimeOffset ExpiresAt);
    private sealed record NativeEnrollmentTokenResponse(string AgentId, string Credential, string AccountEmail);

    private const string CallbackSuccessPage = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>MateMCP connected</title><body style=\"font:16px system-ui;max-width:34rem;margin:12vh auto;padding:2rem;color:#172033\"><h1>MateMCP is connected</h1><p>This computer is now linked to your MateMCP account. Return to MateMCP Companion; setup will finish automatically.</p></body></html>";
    private const string CallbackRetryPage = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>MateMCP sign-in interrupted</title><body style=\"font:16px system-ui;max-width:34rem;margin:12vh auto;padding:2rem;color:#172033\"><h1>Sign-in was interrupted</h1><p>MateMCP could not finish connecting this computer. Return to Companion and retry sign-in.</p></body></html>";
    private const string CallbackExpiredPage = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>MateMCP sign-in expired</title><body style=\"font:16px system-ui;max-width:34rem;margin:12vh auto;padding:2rem;color:#172033\"><h1>Sign-in expired</h1><p>Return to MateMCP Companion and start sign-in again.</p></body></html>";
    private const string CallbackErrorPage = "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>MateMCP sign-in failed</title><body style=\"font:16px system-ui;max-width:34rem;margin:12vh auto;padding:2rem;color:#172033\"><h1>Could not connect MateMCP</h1><p>The sign-in response was invalid or no longer active. Return to Companion and retry.</p></body></html>";
}

public sealed record NativeEnrollmentStartResult(string AuthorizationUrl, DateTimeOffset ExpiresAt);
public sealed record NativeEnrollmentStatus(bool Pending, DateTimeOffset? ExpiresAt);
