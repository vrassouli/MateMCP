using System.Net;
using System.Text.Json;
using MateMCP.Agent.Audit;
using MateMCP.Agent.Context;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Desktop;
using MateMCP.Agent.Diagnostics;
using MateMCP.Agent.Memory;
using MateMCP.Agent.Projects;
using MateMCP.Agent.Relay;
using MateMCP.Agent.Security;
using MateMCP.Agent.Tools;
using MateMCP.Agent.WebResearch;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

if (await CodeModeWorkerEntryPoint.TryRunAsync(args)) return;

var builder = WebApplication.CreateBuilder(args);
var userConfigPath = ConfigurationBootstrap.EnsureUserConfiguration();
var agentDataDirectory = Path.GetDirectoryName(userConfigPath)!;
using var singleInstanceLock = AgentSingleInstanceLock.TryAcquire(agentDataDirectory);
if (singleInstanceLock is null)
{
    Console.Error.WriteLine("MateMCP Agent is already running for this user. Duplicate startup ignored.");
    return;
}

var agentLogStore = new AgentLogStore(Path.Combine(agentDataDirectory, "agent-logs.jsonl"));
builder.Logging.AddProvider(new AgentLogProvider(agentLogStore));
builder.Configuration.AddJsonFile(userConfigPath, optional: false, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables(prefix: "MATEMCP_");
builder.Services.Configure<MateOptions>(builder.Configuration.GetSection(MateOptions.SectionName));
var options = builder.Configuration.GetSection(MateOptions.SectionName).Get<MateOptions>() ?? new MateOptions();

var credentialStore = new AgentCredentialStore();
var localAccessToken = await credentialStore.ResolveLocalAccessTokenAsync(options.AccessToken, userConfigPath, CancellationToken.None);
if (string.IsNullOrWhiteSpace(localAccessToken)) throw new InvalidOperationException("A secure local MateMCP access credential could not be created.");
if (!IPAddress.TryParse(options.BindAddress, out var bindIp)) throw new InvalidOperationException("Mate:BindAddress must be an IP address.");
if (options.AllowInsecureHttp && !IPAddress.IsLoopback(bindIp)) throw new InvalidOperationException("Insecure HTTP is only allowed on a loopback address. Use HTTPS for direct exposure, or keep MateMCP on 127.0.0.1 behind a local TLS reverse proxy such as Caddy.");
if (!options.AllowInsecureHttp && string.IsNullOrWhiteSpace(options.CertificatePath)) throw new InvalidOperationException("HTTPS is required. Configure Mate:CertificatePath or use loopback HTTP behind a trusted local TLS reverse proxy.");

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.Listen(bindIp, options.Port, listen => { if (!options.AllowInsecureHttp) listen.UseHttps(options.CertificatePath!, options.CertificatePassword); });
    kestrel.Limits.MaxRequestBodySize = 4 * 1024 * 1024;
});

builder.Services.AddSingleton(credentialStore);
builder.Services.AddSingleton<IAgentCredentialStore>(credentialStore);
builder.Services.AddSingleton(agentLogStore);
builder.Services.AddSingleton(new LocalAccessCredential(localAccessToken));
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<AgentRequestContextAuthenticator>();
builder.Services.AddSingleton<AgentRequestContextAccessor>();
builder.Services.AddSingleton<AgentRuntimeLimitsProvider>();
builder.Services.AddSingleton<AgentRequestRateLimiter>();
builder.Services.AddSingleton<AgentRequestConcurrencyLimiter>();
builder.Services.AddSingleton(new EnrollmentStateStore(userConfigPath));
builder.Services.AddSingleton(new CodeModeSettingsStore(userConfigPath));
builder.Services.AddSingleton<DeviceManagementService>();
builder.Services.AddSingleton<NativeEnrollmentService>();
builder.Services.AddSingleton<UserSecretStore>();
builder.Services.AddSingleton<ICredentialStore>(sp => sp.GetRequiredService<UserSecretStore>());
builder.Services.AddSingleton<InteractiveShellSessionManager>();
builder.Services.AddSingleton<ProjectRegistry>();
builder.Services.AddSingleton<ProjectConfigurationService>();
builder.Services.AddSingleton(sp => new SkillMemoryStore(sp.GetRequiredService<ProjectRegistry>(), Path.Combine(Path.GetDirectoryName(userConfigPath)!, "skills-memory.json")));
builder.Services.AddSingleton<AuditLog>();
builder.Services.AddSingleton<CodeModeAdmission>();
builder.Services.AddSingleton<CodeModeExecutor>();
builder.Services.AddSingleton<ICodeModeExecutor>(sp => sp.GetRequiredService<CodeModeExecutor>());
builder.Services.AddSingleton<ApprovalPolicyStore>();
builder.Services.AddSingleton<AgentAccessModeStore>();
builder.Services.AddSingleton<CredentialInjectionRateLimiter>();
builder.Services.AddSingleton<CompanionNotificationPresence>();
builder.Services.AddSingleton<LocalNotificationService>();
builder.Services.AddSingleton<ApprovalService>();
builder.Services.AddSingleton<IApprovalService>(sp => sp.GetRequiredService<ApprovalService>());
builder.Services.AddSingleton<AgentActivityGate>();
builder.Services.AddSingleton<ComputerUsePreviewService>();
builder.Services.AddSingleton<AgentPowerSettingsStore>();
builder.Services.AddSingleton<IPowerInhibitor, NativePowerInhibitor>();
builder.Services.AddSingleton<AgentPowerInhibitionService>();
builder.Services.AddSingleton<DesktopUpdateSettingsStore>();
builder.Services.AddSingleton<BackgroundDesktopUpdateService>();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(WebSearchService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MateMCP-WebResearch/1.0");
    client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.5");
    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.8,fa;q=0.7");
});
builder.Services.AddSingleton<WebSearchService>();
builder.Services.AddHttpClient(WebPageReader.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MateMCP-WebReader/1.0");
    client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,text/plain;q=0.9,*/*;q=0.5");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    AutomaticDecompression = DecompressionMethods.All,
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    ConnectCallback = WebPageReader.ConnectToPublicAddressAsync
});
builder.Services.AddSingleton<WebPageReader>();
builder.Services.AddHostedService<AgentPowerInhibitionService>(sp => sp.GetRequiredService<AgentPowerInhibitionService>());
builder.Services.AddHostedService<BackgroundDesktopUpdateService>(sp => sp.GetRequiredService<BackgroundDesktopUpdateService>());
builder.Services.AddHostedService<AgentRuntimeLimitsSyncService>();
builder.Services.AddHostedService<RelayConnector>();

builder.Services.AddMcpServer().WithHttpTransport(o =>
{
    o.SessionMode = HttpServerSessionMode.Stateless;
    o.ConfigureSessionOptions = async (httpContext, options, cancellationToken) =>
    {
        var settings = httpContext.RequestServices.GetRequiredService<CodeModeSettingsStore>();
        var current = await settings.GetAsync(cancellationToken);
        options.ServerInstructions = CodeModeServerInstructions.Build(current.ToolSelectionMode);
    };
}).WithToolsFromAssembly();

var app = builder.Build();
ComputerUseSessionManager.Shared.ConfigureRuntimeLimits(app.Services.GetRequiredService<AgentRuntimeLimitsProvider>());
try
{
    var migration = await app.Services.GetRequiredService<SkillMemoryStore>().MigrateLegacyProjectItemsAsync(CancellationToken.None);
    if (migration.Found > 0)
    {
        app.Logger.LogInformation(
            "Migrated {Migrated}/{Found} legacy project Skills & Memory items into repository SKILL.md files; {ArchivedOnly} remain archive-only at {ArchivePath}.",
            migration.MigratedToRepository, migration.Found, migration.ArchivedOnly, migration.ArchivePath);
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Could not migrate legacy project-scoped Skills & Memory. Existing data was left in place for a later retry.");
}
app.UseMiddleware<BearerTokenMiddleware>();
app.UseMiddleware<AgentRequestRateLimitMiddleware>();
app.UseMiddleware<AgentMcpBodyLimitMiddleware>();
app.UseMiddleware<AgentRequestConcurrencyMiddleware>();
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/mcp"))
    {
        await next();
        return;
    }

    var activity = context.RequestServices.GetRequiredService<AgentActivityGate>();
    if (!activity.TryEnter(out var lease) || lease is null)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "MateMCP Agent is preparing a verified Desktop update. Retry after the Agent restarts." });
        return;
    }

    using (lease)
        await next();
});
app.MapGet("/", (HttpContext context) => IsLoopback(context) ? Results.Redirect("/ui", permanent: false) : Results.NotFound());
app.MapGet("/health", () => Results.Ok(new { service = "MateMCP", status = "ok" }));
app.MapGet("/ui", (HttpContext context) => IsLoopback(context) ? Results.Content(AgentUi.Html, "text/html; charset=utf-8") : Results.NotFound());
app.MapGet("/computer-use/preview", (HttpContext context, ComputerUsePreviewService preview) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    return Results.Ok(preview.GetState());
});
app.MapGet("/computer-use/preview/frame", async (HttpContext context, ComputerUsePreviewService preview, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    var frame = await preview.CaptureFrameAsync(ct);
    return frame is null
        ? Results.NoContent()
        : Results.File(frame.Bytes, frame.MimeType, enableRangeProcessing: false);
});
app.MapGet("/status", (HttpContext context, Microsoft.Extensions.Options.IOptionsMonitor<MateOptions> currentOptions, ProjectRegistry projects, InteractiveShellSessionManager sessions, AgentActivityGate activity) =>
{
    if (!IsLoopback(context)) return Results.NotFound(); var current = currentOptions.CurrentValue;
    var agentVersion = typeof(ProjectRegistry).Assembly.GetName().Version?.ToString() ?? "unknown";
    return Results.Ok(new
    {
        service = "MateMCP",
        version = agentVersion,
        endpoint = $"{(current.AllowInsecureHttp ? "http" : "https")}://{current.BindAddress}:{current.Port}/mcp",
        management = $"http://127.0.0.1:{current.Port}/ui",
        managementApi = new { revision = 7, capabilities = new[] { "device-api-keys", "projects-stable-id", "skills-memory", "global-skills-memory", "repository-skills", "desktop-update", "desktop-update-handoff", "agent-logs", "power-inhibition", "computer-use-preview" } },
        configuration = userConfigPath,
        projects = projects.All.Select(p => p.Name).ToArray(),
        shellApproval = current.RequireShellApproval,
        interactiveSessions = sessions.ActiveSessionCount,
        activity = new
        {
            inUse = activity.IsActive || sessions.ActiveSessionCount > 0,
            activeLeases = activity.ActiveCount,
            activeSince = activity.ActiveSince,
            interactiveSessions = sessions.ActiveSessionCount
        },
        mcpTools = new { count = McpToolCatalog.Names.Count, revision = McpToolCatalog.Revision, names = McpToolCatalog.Names },
        relay = new { current.Relay.Enabled, current.Relay.Url, current.Relay.DeviceId, current.Relay.EnrollmentSuppressed, current.Relay.AccountEmail },
        credentials = OperatingSystem.IsMacOS() ? "macOS Keychain" : OperatingSystem.IsWindows() ? "Windows Credential Manager" : "platform credential store"
    });
});

app.MapGet("/devices", async (HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(await devices.GetStatusAsync(ct)); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
});
app.MapPost("/devices/enrollment/start", async (HttpContext context, NativeEnrollmentService enrollment, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    try { return Results.Ok(await enrollment.StartAsync(ct)); }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException) { return Results.Problem("MateMCP sign-in could not be started.", statusCode: StatusCodes.Status502BadGateway); }
});
app.MapGet("/devices/enrollment/status", (HttpContext context, NativeEnrollmentService enrollment) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    return Results.Ok(enrollment.GetStatus());
});
app.MapDelete("/devices/enrollment/pending", async (HttpContext context, NativeEnrollmentService enrollment, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    await enrollment.CancelAsync(ct);
    return Results.NoContent();
});
app.MapDelete("/devices/current", async (HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        await devices.SignOutCurrentAsync(ct);
        return Results.Ok(new { status = "signed-out", restartRequired = true });
    }
    catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or PlatformNotSupportedException)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapDelete("/devices/{deviceId}", async (string deviceId, HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        await devices.RevokeOtherAsync(deviceId, ct);
        return Results.Ok(new { status = "revoked" });
    }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
});

app.MapGet("/devices/{deviceId}/api-key", async (string deviceId, HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    try { return Results.Ok(await devices.GetApiKeyAsync(deviceId, ct)); }
    catch (InvalidOperationException) { return Results.StatusCode(StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Conflict)
    { return Results.StatusCode((int)ex.StatusCode.Value); }
    catch (HttpRequestException) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
});
app.MapPost("/devices/{deviceId}/api-key", async (string deviceId, HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    try { return Results.Ok(await devices.CreateApiKeyAsync(deviceId, ct)); }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
});
app.MapPost("/devices/{deviceId}/api-key/renew", async (string deviceId, HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    try { return Results.Ok(await devices.RenewApiKeyAsync(deviceId, ct)); }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
});
app.MapPost("/devices/{deviceId}/api-key/revoke", async (string deviceId, HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        await devices.RevokeApiKeyAsync(deviceId, ct);
        return Results.Ok(new { status = "revoked" });
    }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
});
app.MapDelete("/devices/{deviceId}/api-key", async (string deviceId, HttpContext context, DeviceManagementService devices, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        await devices.DeleteApiKeyAsync(deviceId, ct);
        return Results.Ok(new { status = "deleted" });
    }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway); }
});
app.MapGet("/desktop-update", async (HttpContext context, BackgroundDesktopUpdateService updates, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    return Results.Ok(await updates.GetStatusAsync(ct));
});
app.MapPut("/desktop-update/auto", async (DesktopAutoUpdateUpdate update, HttpContext context, DesktopUpdateSettingsStore settings, BackgroundDesktopUpdateService updates, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    await settings.SetAutoUpdateEnabledAsync(update.Enabled, ct);
    updates.RequestCheck();
    return Results.Ok(await updates.GetStatusAsync(ct));
});
app.MapGet("/desktop-update/readiness", (HttpContext context, AgentActivityGate activity, InteractiveShellSessionManager sessions, ApprovalService approvals) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    var interactiveSessions = sessions.ActiveSessionCount;
    var pendingApprovals = approvals.GetPending().Count;
    var ready = activity.ActiveCount == 0 && !activity.IsDraining && interactiveSessions == 0 && pendingApprovals == 0;
    return Results.Ok(new
    {
        ready,
        drainHeld = false,
        activeLeases = activity.ActiveCount,
        interactiveSessions,
        pendingApprovals,
        message = ready
            ? "MateMCP is idle and ready for a Desktop update."
            : "Waiting for active MateMCP work, shell sessions, or approvals to finish."
    });
});
app.MapPost("/desktop-update/handoff", (HttpContext context, bool? force, AgentActivityGate activity, InteractiveShellSessionManager sessions, ApprovalService approvals) =>
{
    if (!IsLoopback(context)) return Results.NotFound();

    if (force == true)
    {
        activity.ForceBeginDrain();
        return Results.Ok(new
        {
            ready = true,
            drainHeld = true,
            activeLeases = activity.ActiveCount,
            interactiveSessions = sessions.ActiveSessionCount,
            pendingApprovals = approvals.GetPending().Count,
            message = "Forced update handoff is active. New MateMCP work is blocked; current work may be interrupted by installation."
        });
    }
if (!activity.TryBeginDrain())
    {
        return Results.Ok(new
        {
            ready = false,
            drainHeld = false,
            activeLeases = activity.ActiveCount,
            interactiveSessions = sessions.ActiveSessionCount,
            pendingApprovals = approvals.GetPending().Count,
            message = "Waiting for active MateMCP work to finish."
        });
    }

    var interactiveSessions = sessions.ActiveSessionCount;
    var pendingApprovals = approvals.GetPending().Count;
    if (interactiveSessions != 0 || pendingApprovals != 0)
    {
        activity.CancelDrain();
        return Results.Ok(new
        {
            ready = false,
            drainHeld = false,
            activeLeases = activity.ActiveCount,
            interactiveSessions,
            pendingApprovals,
            message = "Waiting for active shell sessions or approvals to finish."
        });
    }

    return Results.Ok(new
    {
        ready = true,
        drainHeld = true,
        activeLeases = 0,
        interactiveSessions = 0,
        pendingApprovals = 0,
        message = "Agent activity is drained. Desktop installation can start safely."
    });
});
app.MapDelete("/desktop-update/handoff", (HttpContext context, AgentActivityGate activity) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    activity.CancelDrain();
    return Results.Ok(new { status = "released" });
});
app.MapGet("/code-mode/settings", async (HttpContext context, CodeModeSettingsStore settings, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    return Results.Ok(await settings.GetAsync(ct));
});
app.MapPut("/code-mode/settings", async (CodeModeSettingsUpdate update, HttpContext context, CodeModeSettingsStore settings, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        var result = await settings.UpdateAsync(update, ct);
        await audit.WriteAsync("codemode.settings", "Mate:CodeMode", $"toolSelection={result.ToolSelectionMode};isolatedWorkerEnabled={result.IsolatedWorkerEnabled}", ct);
        return Results.Ok(result);
    }
    catch (PlatformNotSupportedException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
    catch (ArgumentOutOfRangeException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
    {
        return Results.Problem("Could not persist Code Mode settings: " + ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});
app.MapGet("/power", async (HttpContext context, AgentPowerInhibitionService power, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    return Results.Ok(await power.GetStatusAsync(ct));
});
app.MapPut("/power/prevent-sleep", async (AgentPowerPreferenceUpdate update, HttpContext context, AgentPowerSettingsStore settings, AgentPowerInhibitionService power, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    await settings.SetPreventSleepWhileInUseAsync(update.Enabled, ct);
    power.RequestReconcile();
    return Results.Ok(await power.GetStatusAsync(ct));
});

app.MapGet("/skills-memory", async (HttpContext context, SkillMemoryStore store, string? scope, string? project, string? type, string? text, bool? includeDisabled, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(await store.SearchAsync(scope, project, type, text, includeDisabled ?? false, ct)); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapGet("/skills-memory/{id}", async (string id, HttpContext context, SkillMemoryStore store, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(await store.GetAsync(id, ct)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});
app.MapPost("/skills-memory", async (SkillMemoryUpdate update, HttpContext context, SkillMemoryStore store, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        var item = await store.CreateAsync(update, ct);
        await audit.WriteAsync("memory.create", item.Id, $"{item.Source}:{item.Scope}:{item.Project ?? "global"}", ct);
        return Results.Created($"/skills-memory/{item.Id}", item);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapPut("/skills-memory/{id}", async (string id, SkillMemoryUpdate update, HttpContext context, SkillMemoryStore store, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        var item = await store.UpdateAsync(id, update, ct);
        await audit.WriteAsync("memory.update", item.Id, $"{item.Source}:{item.Scope}:{item.Project ?? "global"}", ct);
        return Results.Ok(item);
    }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapDelete("/skills-memory/{id}", async (string id, HttpContext context, SkillMemoryStore store, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    var removed = await store.DeleteAsync(id, ct);
    if (!removed) return Results.NotFound();
    await audit.WriteAsync("memory.delete", id, "user", ct);
    return Results.Ok(new { status = "removed" });
});

app.MapGet("/logs", (HttpContext context, AgentLogStore logs, long? after, int? limit, string? level, string? text) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    LogLevel? minimumLevel = null;
    if (!string.IsNullOrWhiteSpace(level))
    {
        if (!Enum.TryParse<LogLevel>(level, true, out var parsed) || parsed == LogLevel.None)
            return Results.BadRequest(new { error = "Unknown log level." });
        minimumLevel = parsed;
    }
    var entries = logs.Read(Math.Max(0, after ?? 0), limit ?? 500, minimumLevel, text);
    return Results.Ok(new { entries, cursor = logs.LatestId });
});
app.MapDelete("/logs", async (HttpContext context, AgentLogStore logs, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    logs.Clear();
    await audit.WriteAsync("diagnostics.logs", "agent", "cleared", ct);
    return Results.Ok(new { status = "cleared" });
});

app.MapPost("/companion/notifications/ready", (HttpContext context, CompanionNotificationPresence presence) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    presence.MarkReady();
    return Results.Ok(new { status = "ready" });
});

app.MapGet("/approvals", (HttpContext context, ApprovalService approvals) => IsLoopback(context) ? Results.Ok(approvals.GetPending()) : Results.NotFound());
app.MapPost("/approvals/{id}/{decision}", (string id, string decision, HttpContext context, ApprovalService approvals) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    var parsed = decision switch { "allow" => ApprovalDecision.AllowOnce, "allow-session" => ApprovalDecision.AllowSession, "allow-always" => ApprovalDecision.AllowAlways, "deny" => ApprovalDecision.Deny, _ => (ApprovalDecision?)null };
    if (parsed is null) return Results.BadRequest();
    return approvals.Decide(id, parsed.Value) ? Results.Ok(new { status = decision }) : Results.NotFound();
});
app.MapGet("/approval-policies", async (HttpContext context, ApprovalService approvals, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound(); return Results.Ok(await approvals.GetPoliciesAsync(ct));
});
app.MapDelete("/approval-policies", async (string capability, string target, HttpContext context, ApprovalService approvals, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound(); return await approvals.RemovePolicyAsync(capability, target, ct) ? Results.Ok(new { status = "removed" }) : Results.NotFound();
});
app.MapGet("/credential-audit", async (HttpContext context, AuditLog audit, int? limit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    return Results.Ok(await audit.ReadCredentialUsageAsync(limit ?? 200, ct));
});
app.MapGet("/audit", async (HttpContext context, AuditLog audit, int? limit, DateTimeOffset? from, DateTimeOffset? to,
    string? project, string? capability, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(await audit.ReadAsync(limit ?? 200, from, to, project, capability, ct)); }
    catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
});
app.MapDelete("/audit", async (HttpContext context, AuditLog audit, DateTimeOffset? before, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    if (before is null) return Results.BadRequest(new { error = "The before cutoff is required." });
    var deleted = await audit.DeleteBeforeAsync(before.Value, ct);
    return Results.Ok(new { deleted });
});

app.MapGet("/shell/sessions", (HttpContext context, InteractiveShellSessionManager sessions) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    return Results.Ok(sessions.List());
});
app.MapGet("/shell/sessions/{id}", (string id, int? offset, HttpContext context, InteractiveShellSessionManager sessions) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(sessions.Read(id, Math.Max(0, offset ?? 0))); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});
app.MapPost("/shell/sessions/{id}/input", async (string id, ShellInput update, HttpContext context, InteractiveShellSessionManager sessions, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        await sessions.WriteAsync(id, update.Text ?? string.Empty, update.Submit, ct);
        await audit.WriteAsync("shell.session.ui-input", id, $"chars:{update.Text?.Length ?? 0};submit:{update.Submit}", ct);
        return Results.Ok(new { status = "written" });
    }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
});
app.MapDelete("/shell/sessions/{id}", async (string id, HttpContext context, InteractiveShellSessionManager sessions, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    var closed = sessions.Close(id);
    await audit.WriteAsync("shell.session.ui-close", id, closed ? "closed" : "not-found", ct);
    return closed ? Results.Ok(new { status = "closed" }) : Results.NotFound();
});

app.MapGet("/projects", (HttpContext context, ProjectRegistry projects) => IsLoopback(context) ? Results.Ok(projects.All.OrderBy(p => p.Name).ToArray()) : Results.NotFound());
app.MapPost("/projects", (ProjectUpdate update, HttpContext context, ProjectConfigurationService projects) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(projects.Add(update)); } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
});
app.MapPut("/projects/{name}", (string name, ProjectUpdate update, HttpContext context, ProjectConfigurationService projects) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(projects.Update(name, update)); } catch (KeyNotFoundException) { return Results.NotFound(); } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
});
app.MapDelete("/projects/{name}", (string name, HttpContext context, ProjectConfigurationService projects) =>
{
    if (!IsLoopback(context)) return Results.NotFound(); return projects.Remove(name) ? Results.Ok(new { status = "removed" }) : Results.NotFound();
});

app.MapGet("/secrets", async (HttpContext context, UserSecretStore secrets, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try { return Results.Ok(await secrets.ListAsync(ct)); }
    catch (PlatformNotSupportedException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status501NotImplemented); }
});
app.MapPost("/secrets", async (SecretUpdate update, HttpContext context, UserSecretStore secrets, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        await secrets.SaveAsync(update.Name, update.Value, update.Description, update.Kind, update.AllowedTools, ct);
        await audit.WriteAsync("secret.manage", update.Name, "saved", ct);
        return Results.Ok(new { update.Name, type = update.Kind.ToString(), allowedTools = update.AllowedTools });
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
});
app.MapPut("/secrets/{name}", async (string name, SecretMetadataUpdate update, HttpContext context, UserSecretStore secrets, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        var updated = await secrets.UpdateMetadataAsync(name, update.Description, update.Kind, update.AllowedTools, ct);
        if (updated is null) return Results.NotFound();
        await audit.WriteAsync("secret.manage", name, "metadata-updated", ct);
        return Results.Ok(updated);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
});
app.MapDelete("/secrets/{name}", async (string name, HttpContext context, UserSecretStore secrets, AuditLog audit, CancellationToken ct) =>
{
    if (!IsLoopback(context)) return Results.NotFound();
    try
    {
        var removed = await secrets.DeleteAsync(name, ct);
        if (removed) await audit.WriteAsync("secret.manage", name, "removed", ct);
        return removed ? Results.Ok(new { status = "removed" }) : Results.NotFound();
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or PlatformNotSupportedException) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
});

app.MapMcp("/mcp");
try
{
    app.Run();
}
catch (IOException ex) when (IsAddressInUse(ex))
{
    app.Logger.LogCritical(ex, "MateMCP Agent could not bind {BindAddress}:{Port} because the endpoint is already in use.", options.BindAddress, options.Port);
    Console.Error.WriteLine($"MateMCP Agent could not start because {options.BindAddress}:{options.Port} is already in use by another process.");
    Environment.ExitCode = 1;
}

static bool IsAddressInUse(Exception exception)
    => exception is Microsoft.AspNetCore.Connections.AddressInUseException
       || (exception.InnerException is not null && IsAddressInUse(exception.InnerException));

static bool IsLoopback(HttpContext context) => AgentRequestGuards.IsLoopback(context.Connection.RemoteIpAddress);

public sealed record SecretUpdate(string Name, string Value, string? Description, CredentialKind Kind = CredentialKind.Password,
    IReadOnlyCollection<string>? AllowedTools = null);
public sealed record SecretMetadataUpdate(string? Description, CredentialKind Kind = CredentialKind.Password,
    IReadOnlyCollection<string>? AllowedTools = null);
public sealed record ShellInput(string? Text, bool Submit = true);
public sealed record DesktopAutoUpdateUpdate(bool Enabled);
public sealed record AgentPowerPreferenceUpdate(bool Enabled);
