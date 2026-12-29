using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace MateMCP.Agent.Companion.Services;

public sealed class AgentApiClient : IDisposable
{
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public AgentApiClient()
    {
        var configured = Environment.GetEnvironmentVariable("MATEMCP_COMPANION_AGENT_URL");
        var baseUrl = string.IsNullOrWhiteSpace(configured) ? "http://127.0.0.1:45871/" : configured.TrimEnd('/') + "/";
        _http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task<AgentStatus?> GetStatusAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<AgentStatus>("status", Json, ct);

    public async Task<IReadOnlyList<CompanionProjectInfo>> GetProjectsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<List<CompanionProjectInfo>>("projects", Json, ct) ?? [];

    public async Task<DeviceApiKeyIssue> GetDeviceApiKeyAsync(string deviceId, CancellationToken ct = default)
        => await _http.GetFromJsonAsync<DeviceApiKeyIssue>($"devices/{Uri.EscapeDataString(deviceId)}/api-key", Json, ct)
            ?? throw new InvalidOperationException("The Agent returned an empty API-key response.");

    public async Task<DeviceApiKeyIssue> CreateDeviceApiKeyAsync(string deviceId, CancellationToken ct = default)
        => await SendDeviceApiKeyIssueAsync($"devices/{Uri.EscapeDataString(deviceId)}/api-key", ct);

    public async Task<DeviceApiKeyIssue> RenewDeviceApiKeyAsync(string deviceId, CancellationToken ct = default)
        => await SendDeviceApiKeyIssueAsync($"devices/{Uri.EscapeDataString(deviceId)}/api-key/renew", ct);

    public async Task RevokeDeviceApiKeyAsync(string deviceId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync($"devices/{Uri.EscapeDataString(deviceId)}/api-key/revoke", null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task DeleteDeviceApiKeyAsync(string deviceId, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"devices/{Uri.EscapeDataString(deviceId)}/api-key", ct);
        response.EnsureSuccessStatusCode();
    }

    private async Task<DeviceApiKeyIssue> SendDeviceApiKeyIssueAsync(string path, CancellationToken ct)
    {
        using var response = await _http.PostAsync(path, null, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DeviceApiKeyIssue>(Json, ct)
            ?? throw new InvalidOperationException("The Agent returned an empty API-key response.");
    }
    public async Task<DeviceManagementStatus?> GetDevicesAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<DeviceManagementStatus>("devices", Json, ct);

    public async Task<NativeEnrollmentStartResult?> StartNativeEnrollmentAsync(CancellationToken ct = default)
    {
        using var response = await _http.PostAsync("devices/enrollment/start", null, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<NativeEnrollmentStartResult>(Json, ct);
    }

    public async Task<NativeEnrollmentStatus?> GetNativeEnrollmentStatusAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<NativeEnrollmentStatus>("devices/enrollment/status", Json, ct);

    public async Task CancelNativeEnrollmentAsync(CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync("devices/enrollment/pending", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task SignOutCurrentDeviceAsync(CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync("devices/current", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task RevokeDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"devices/{Uri.EscapeDataString(deviceId)}", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<DesktopBackgroundUpdateStatus?> GetDesktopUpdateStatusAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<DesktopBackgroundUpdateStatus>("desktop-update", Json, ct);

    public async Task<DesktopBackgroundUpdateStatus?> SetDesktopAutoUpdateAsync(bool enabled, CancellationToken ct = default)
    {
        using var response = await _http.PutAsJsonAsync("desktop-update/auto", new { Enabled = enabled }, Json, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DesktopBackgroundUpdateStatus>(Json, ct);
    }

    public async Task<DesktopUpdateReadiness?> GetDesktopUpdateReadinessAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<DesktopUpdateReadiness>("desktop-update/readiness", Json, ct);

    public async Task<DesktopUpdateReadiness?> BeginDesktopUpdateHandoffAsync(bool force = false, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync($"desktop-update/handoff?force={force.ToString().ToLowerInvariant()}", null, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DesktopUpdateReadiness>(Json, ct);
    }

    public async Task ReleaseDesktopUpdateHandoffAsync(CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync("desktop-update/handoff", ct);
        response.EnsureSuccessStatusCode();
    }
    public async Task<ComputerUsePreviewState?> GetComputerUsePreviewAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<ComputerUsePreviewState>("computer-use/preview", Json, ct);

    public async Task<ComputerUsePreviewFrame?> GetComputerUsePreviewFrameAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("computer-use/preview/frame", ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        var mimeType = response.Content.Headers.ContentType?.MediaType ?? "image/png";
        return new ComputerUsePreviewFrame(bytes, mimeType);
    }

    public async Task<CodeModeSettings?> GetCodeModeSettingsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<CodeModeSettings>("code-mode/settings", Json, ct);

    public async Task<CodeModeSettings?> UpdateCodeModeSettingsAsync(CodeModeSettingsUpdate update, CancellationToken ct = default)
    {
        using var response = await _http.PutAsJsonAsync("code-mode/settings", update, Json, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CodeModeSettings>(Json, ct);
    }

    public async Task<AgentPowerStatus?> GetPowerStatusAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<AgentPowerStatus>("power", Json, ct);

    public async Task<AgentPowerStatus?> SetPreventSleepWhileInUseAsync(bool enabled, CancellationToken ct = default)
    {
        using var response = await _http.PutAsJsonAsync("power/prevent-sleep", new { Enabled = enabled }, Json, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentPowerStatus>(Json, ct);
    }

    public async Task<IReadOnlyList<PendingApproval>> GetApprovalsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<List<PendingApproval>>("approvals", Json, ct) ?? [];

    public async Task MarkApprovalNotificationsReadyAsync(CancellationToken ct = default)
    {
        using var response = await _http.PostAsync("companion/notifications/ready", null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task DecideApprovalAsync(string id, string decision, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync($"approvals/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(decision)}", null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<UserSecretInfo>> GetSecretsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<List<UserSecretInfo>>("secrets", Json, ct) ?? [];

    public async Task SaveSecretAsync(string name, string value, string? description, IReadOnlyCollection<string>? allowedTools, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("secrets", new
        {
            Name = name,
            Value = value,
            Description = description,
            Kind = 0,
            AllowedTools = allowedTools
        }, Json, ct);
        await EnsureSuccessOrThrowProblemAsync(response, ct);
    }

    public async Task<UserSecretInfo?> UpdateSecretMetadataAsync(string name, string? description,
        IReadOnlyCollection<string>? allowedTools, CancellationToken ct = default)
    {
        using var response = await _http.PutAsJsonAsync($"secrets/{Uri.EscapeDataString(name)}", new
        {
            Description = description,
            Kind = 0,
            AllowedTools = allowedTools
        }, Json, ct);
        await EnsureSuccessOrThrowProblemAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<UserSecretInfo>(Json, ct);
    }

    internal static async Task EnsureSuccessOrThrowProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;

        string? detail = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "detail", "error", "title" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                        {
                            var candidate = prop.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(candidate))
                            {
                                detail = candidate.Length <= 300 ? candidate : candidate[..300];
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException)
        {
            // Fall back to the standard HTTP status description below.
        }

        var message = detail ?? $"Response status code does not indicate success: {(int)response.StatusCode} ({response.ReasonPhrase}).";
        throw new HttpRequestException(message, null, response.StatusCode);
    }

    public async Task DeleteSecretAsync(string name, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"secrets/{Uri.EscapeDataString(name)}", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<SkillMemoryItem>> GetSkillMemoryAsync(string? scope = null, string? project = null, string? type = null, string? text = null, CancellationToken ct = default)
    {
        var query = "skills-memory?includeDisabled=true";
        if (!string.IsNullOrWhiteSpace(scope)) query += "&scope=" + Uri.EscapeDataString(scope);
        if (!string.IsNullOrWhiteSpace(project)) query += "&project=" + Uri.EscapeDataString(project);
        if (!string.IsNullOrWhiteSpace(type)) query += "&type=" + Uri.EscapeDataString(type);
        if (!string.IsNullOrWhiteSpace(text)) query += "&text=" + Uri.EscapeDataString(text);
        return await _http.GetFromJsonAsync<List<SkillMemoryItem>>(query, Json, ct) ?? [];
    }

    public async Task<SkillMemoryItem?> SaveSkillMemoryAsync(string? id, SkillMemoryEdit update, CancellationToken ct = default)
    {
        using var response = id is null
            ? await _http.PostAsJsonAsync("skills-memory", update, Json, ct)
            : await _http.PutAsJsonAsync($"skills-memory/{Uri.EscapeDataString(id)}", update, Json, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<SkillMemoryItem>(Json, ct);
    }

    public async Task DeleteSkillMemoryAsync(string id, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"skills-memory/{Uri.EscapeDataString(id)}", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<AgentLogBatch> GetAgentLogsAsync(long after = 0, int limit = 500, string? level = null, string? text = null, CancellationToken ct = default)
    {
        var query = $"logs?after={Math.Max(0, after)}&limit={Math.Clamp(limit, 1, 1000)}";
        if (!string.IsNullOrWhiteSpace(level)) query += "&level=" + Uri.EscapeDataString(level);
        if (!string.IsNullOrWhiteSpace(text)) query += "&text=" + Uri.EscapeDataString(text);
        return await _http.GetFromJsonAsync<AgentLogBatch>(query, Json, ct) ?? new AgentLogBatch([], after);
    }

    public async Task ClearAgentLogsAsync(CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync("logs", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<ShellSessionSnapshot>> GetShellSessionsAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<List<ShellSessionSnapshot>>("shell/sessions", Json, ct) ?? [];

    public async Task<ShellSessionSnapshot?> ReadShellSessionAsync(string id, int offset, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(
            $"shell/sessions/{Uri.EscapeDataString(id)}?offset={Math.Max(0, offset)}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ShellSessionSnapshot>(Json, ct);
    }

    public async Task SendShellInputAsync(string id, string text, bool submit = true, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync($"shell/sessions/{Uri.EscapeDataString(id)}/input", new { Text = text, Submit = submit }, Json, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task CloseShellSessionAsync(string id, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync($"shell/sessions/{Uri.EscapeDataString(id)}", ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<AuditEntry>> GetAuditAsync(int limit = 200, DateTimeOffset? from = null,
        DateTimeOffset? to = null, string? project = null, string? capability = null, CancellationToken ct = default)
    {
        var query = $"audit?limit={Math.Clamp(limit, 1, 1000)}";
        if (from is not null) query += "&from=" + Uri.EscapeDataString(from.Value.ToString("o", CultureInfo.InvariantCulture));
        if (to is not null) query += "&to=" + Uri.EscapeDataString(to.Value.ToString("o", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(project)) query += "&project=" + Uri.EscapeDataString(project.Trim());
        if (!string.IsNullOrWhiteSpace(capability)) query += "&capability=" + Uri.EscapeDataString(capability.Trim());
        return await _http.GetFromJsonAsync<List<AuditEntry>>(query, Json, ct) ?? [];
    }

    public async Task<int> CleanupAuditAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync(
            "audit?before=" + Uri.EscapeDataString(before.ToString("o", CultureInfo.InvariantCulture)), ct);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AuditCleanupResult>(Json, ct);
        return result?.Deleted ?? 0;
    }

    public void Dispose() => _http.Dispose();
}

public sealed record AgentStatus(string Service, string Endpoint, string Management, string Configuration, IReadOnlyList<string> Projects,
    bool ShellApproval, int InteractiveSessions, RelayStatus Relay, string Credentials, AgentActivityStatus? Activity = null);
public sealed record AgentActivityStatus(bool InUse, int ActiveLeases, DateTimeOffset? ActiveSince, int InteractiveSessions);
public sealed record AgentPowerStatus(bool PreventSleepWhileInUse, bool Supported, bool InUse, bool SleepPrevented, string Message, string? LastError = null);
public sealed record CompanionProjectInfo(string Id, string Name, string Root, bool Read, bool Write, bool Shell, bool Available);

public sealed record DeviceApiKeyIssue(string ApiKey, DateTimeOffset CreatedAt, string KeyId = "");
public sealed record NativeEnrollmentStartResult(string AuthorizationUrl, DateTimeOffset ExpiresAt);
public sealed record NativeEnrollmentStatus(bool Pending, DateTimeOffset? ExpiresAt);

public sealed record DesktopBackgroundUpdateStatus(bool AutoUpdateEnabled, string State, string Message,
    DateTimeOffset? LastChangedAt, long InstalledAssetId, string? LastFailure);
public sealed record DesktopUpdateReadiness(bool Ready, bool DrainHeld, int ActiveLeases, int InteractiveSessions, int PendingApprovals, string Message);
public sealed record RelayStatus(bool Enabled, string? Url, string? DeviceId, bool EnrollmentSuppressed = false, string? AccountEmail = null);
public sealed record PendingApproval(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string Capability, string Target, string Summary, string? Risk = null, string? Effect = null);
public sealed record UserSecretInfo(string Name, string? Description, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Kind, IReadOnlyList<string>? AllowedTools);
public sealed record ShellSessionSnapshot(string SessionId, int ProcessId, string Output, int NextOffset, bool OutputTruncated, bool Exited,
    int? ExitCode, string WorkingDirectory, DateTimeOffset CreatedAt, DateTimeOffset LastTouched);
public sealed record AuditEntry(DateTimeOffset Timestamp, string Capability, string Target, string Result, string? Credential, string? Tool, string? Project = null);
public sealed record AuditCleanupResult(int Deleted);

public sealed record SkillMemoryItem(string Id, string Title, string Type, string Scope, string? Project, IReadOnlyList<string> Tags, string? Description, string Content, string Source, string UpdatedBy, bool Enabled, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool Archived = false);
public sealed record SkillMemoryEdit(string Title, string Type, string Scope, string? Project, IReadOnlyList<string>? Tags, string? Description, string Content, string Source = "user", bool Enabled = true, bool Archived = false);

public sealed record AgentLogEntry(long Id, DateTimeOffset Timestamp, int Level, string Category, string Message);
public sealed record AgentLogBatch(IReadOnlyList<AgentLogEntry> Entries, long Cursor);
public sealed record ComputerUsePreviewState(
    bool Active, bool Blocked, string? WindowId, string? WindowTitle, string? Application, int? ProcessId,
    double? CursorX, double? CursorY, string? LastAction, string CaptureBackend, string? CaptureError,
    DateTimeOffset? UpdatedAt, long Revision);
public sealed record ComputerUsePreviewFrame(byte[] Bytes, string MimeType);

public sealed record CodeModeSettings(int ToolSelectionMode, bool IsolatedWorkerEnabled, bool IsolatedWorkerSupported, string? IsolationUnavailableReason, bool IsolationEnvironmentOverride = false, bool RestartRequired = false);
public sealed record CodeModeSettingsUpdate(int ToolSelectionMode, bool IsolatedWorkerEnabled);
