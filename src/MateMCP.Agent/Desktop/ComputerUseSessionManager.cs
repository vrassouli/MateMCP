using System.Text.Json;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Context;

namespace MateMCP.Agent.Desktop;

public sealed record ComputerUseStatus(
    bool Active,
    bool Blocked,
    string? SessionId,
    string? Mode,
    string? Target,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastActivityAt,
    DateTimeOffset? RevokedAt,
    string? RevokeReason,
    string? OwnerClientName = null);

public sealed record ComputerUseIndicator(
    bool Blocked,
    string? Mode,
    DateTimeOffset? StartedAt,
    DateTimeOffset? LastActivityAt,
    DateTimeOffset? RevokedAt,
    string? OwnerClientName = null);

/// <summary>
/// Tracks a privacy-visible local Computer Use session independently from short-lived MCP request leases.
/// A local Stop is represented by a sentinel beside the Agent configuration, so Companion can revoke control
/// without relying on Relay or on an in-flight MCP request. Every visual/input action checks the sentinel.
/// </summary>
public sealed class ComputerUseSessionManager
{
    public const string StatusFileName = "computer-use-status.json";
    public const string IndicatorFileName = "computer-use-indicator.json";
    public const string StopFileName = "computer-use.stop";
    public static ComputerUseSessionManager Shared { get; } = new();
    public static readonly TimeSpan ActiveIdleWindow = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan OwnerLeaseIdleWindow = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _sync = new();
    private readonly TimeProvider _clock;
    private readonly AsyncLocal<RequestScope?> _currentRequest = new();
    private readonly HashSet<RequestScope> _ownerRequests = new();
    private readonly string _dataDirectory;
    private readonly string _statusPath;
    private readonly string _indicatorPath;
    private readonly string _stopPath;
    private string? _sessionId;
    private string? _mode;
    private string? _target;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _lastActivityAt;
    private bool _blocked;
    private DateTimeOffset? _revokedAt;
    private string? _revokeReason;
    private string? _ownerClientKey;
    private string? _ownerClientName;
    private string? _ownerSessionId;
    private DateTimeOffset? _ownerLastActivityAt;
    private AgentRuntimeLimitsProvider? _runtimeLimits;
    private TimeSpan _ownerLeaseDuration = OwnerLeaseIdleWindow;

    internal void ConfigureRuntimeLimits(AgentRuntimeLimitsProvider provider)
    {
        lock (_sync) _runtimeLimits = provider;
    }

    public ComputerUseSessionManager(string? dataDirectory = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _dataDirectory = string.IsNullOrWhiteSpace(dataDirectory)
            ? ConfigurationBootstrap.GetUserDataDirectory()
            : Path.GetFullPath(dataDirectory);
        _statusPath = Path.Combine(_dataDirectory, StatusFileName);
        _indicatorPath = Path.Combine(_dataDirectory, IndicatorFileName);
        _stopPath = Path.Combine(_dataDirectory, StopFileName);
    }

    internal IDisposable BeginRequestScope()
    {
        var scope = new RequestScope(this, _currentRequest.Value);
        _currentRequest.Value = scope;
        return scope;
    }

    private void EndRequestScope(RequestScope scope)
    {
        lock (_sync)
        {
            if (_ownerRequests.Remove(scope) && _ownerClientKey is not null)
                _ownerLastActivityAt = _clock.GetUtcNow();
        }
        if (ReferenceEquals(_currentRequest.Value, scope))
            _currentRequest.Value = scope.Previous;
    }

    private sealed class RequestScope(ComputerUseSessionManager manager, RequestScope? previous) : IDisposable
    {
        private int _disposed;
        public RequestScope? Previous { get; } = previous;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                manager.EndRequestScope(this);
        }
    }

    public ComputerUseStatus GetStatus()
    {
        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            SyncExternalControl_NoLock();
            ExpireOwnerLease_NoLock(now);
            var status = Snapshot(now);
            Persist_NoLock(status);
            return status;
        }
    }

    public void EnsureAvailable(AgentRequestContext? owner = null)
    {
        var now = _clock.GetUtcNow();
        lock (_sync)
        {
            SyncExternalControl_NoLock();
            if (_blocked)
                throw new InvalidOperationException("Computer Use was stopped by the local user. Resume it locally before issuing more visual or input actions.");

            EnsureOwnerLease_NoLock(ResolveOwner(owner), now);
            Persist_NoLock(Snapshot(now));
        }
    }
    public ComputerUseStatus Touch(string mode, string? target = null, AgentRequestContext? owner = null)
    {
        if (string.IsNullOrWhiteSpace(mode)) throw new ArgumentException("Computer Use mode is required.", nameof(mode));
        var now = _clock.GetUtcNow();
        lock (_sync)
        {
            SyncExternalControl_NoLock();
            if (_blocked)
                throw new InvalidOperationException("Computer Use was stopped by the local user. Resume it locally before issuing more visual or input actions.");

            EnsureOwnerLease_NoLock(ResolveOwner(owner), now);

            var wasActive = IsActive(now);
            if (!wasActive)
            {
                _sessionId = Guid.NewGuid().ToString("n");
                _startedAt = now;
            }

            _mode = mode.Trim();
            _target = string.IsNullOrWhiteSpace(target) ? null : Trim(target, 160);
            _lastActivityAt = now;
            var status = Snapshot(now);
            Persist_NoLock(status);
            return status;
        }
    }

    public ComputerUseStatus Release(AgentRequestContext? owner = null)
    {
        var now = _clock.GetUtcNow();
        lock (_sync)
        {
            SyncExternalControl_NoLock();
            ExpireOwnerLease_NoLock(now);
            if (_ownerClientKey is not null)
            {
                var identity = ResolveOwner(owner);
                if (!IsSameOwner_NoLock(identity))
                    throw new UnauthorizedAccessException($"Computer Use is leased by '{_ownerClientName ?? "another AI client"}'. Only the owning client can release it.");

                if (_ownerRequests.Any(scope => !ReferenceEquals(scope, _currentRequest.Value)))
                    throw new InvalidOperationException("Computer Use has an in-flight operation. Release it after that operation completes.");
                ClearOwnerLease_NoLock();
                _sessionId = null;
                _mode = null;
                _target = null;
                _startedAt = null;
                _lastActivityAt = null;
            }

            var status = Snapshot(now);
            Persist_NoLock(status);
            return status;
        }
    }
    public ComputerUseStatus Stop(string reason = "Stopped by local user")
    {
        var now = _clock.GetUtcNow();
        lock (_sync)
        {
            Directory.CreateDirectory(_dataDirectory);
            File.WriteAllText(_stopPath, now.ToString("O") + Environment.NewLine);
            ConfigurationBootstrap.TryRestrictPermissions(_stopPath);
            _blocked = true;
            _revokedAt = now;
            _revokeReason = Trim(string.IsNullOrWhiteSpace(reason) ? "Stopped by local user" : reason, 240);
            _lastActivityAt = null;
            ClearOwnerLease_NoLock();
            var status = Snapshot(now);
            Persist_NoLock(status);
            return status;
        }
    }

    public ComputerUseStatus Resume()
    {
        lock (_sync)
        {
            DeleteStopSentinel_NoThrow();
            ResetBlock_NoLock();
            var status = Snapshot(_clock.GetUtcNow());
            Persist_NoLock(status);
            return status;
        }
    }

    private void SyncExternalControl_NoLock()
    {
        if (File.Exists(_stopPath))
        {
            if (_blocked) return;
            _blocked = true;
            _revokedAt = _clock.GetUtcNow();
            _revokeReason = "Stopped from local Companion.";
            _lastActivityAt = null;
            ClearOwnerLease_NoLock();
            Persist_NoLock(Snapshot(_clock.GetUtcNow()));
            return;
        }

        // Removing the local stop sentinel is the explicit local Resume action. Never restore the old session.
        if (_blocked)
        {
            ResetBlock_NoLock();
            Persist_NoLock(Snapshot(_clock.GetUtcNow()));
        }
    }

    private void ResetBlock_NoLock()
    {
        _blocked = false;
        _sessionId = null;
        _mode = null;
        _target = null;
        _startedAt = null;
        _lastActivityAt = null;
        _revokedAt = null;
        _revokeReason = null;
        ClearOwnerLease_NoLock();
    }

    private void DeleteStopSentinel_NoThrow()
    {
        try { if (File.Exists(_stopPath)) File.Delete(_stopPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Persist_NoLock(ComputerUseStatus status)
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            WriteAtomic(_statusPath, JsonSerializer.Serialize(status, Json), privateFile: true);

            // The Companion only needs a non-sensitive indicator. Do not expose session id, target/window title,
            // or revoke reason here; the full status stays private to the Agent user/process.
            var indicator = new ComputerUseIndicator(
                status.Blocked,
                status.Mode,
                status.StartedAt,
                status.LastActivityAt,
                status.RevokedAt,
                status.OwnerClientName);
            WriteAtomic(_indicatorPath, JsonSerializer.Serialize(indicator, Json), privateFile: false);
        }
        catch (IOException)
        {
            // Session safety remains enforced in-memory and through the stop sentinel even if persistence fails.
        }
        catch (UnauthorizedAccessException)
        {
            // Indicator/status visibility is best-effort; do not disable the safety gate if files cannot be written.
        }
    }

    private static void WriteAtomic(string path, string content, bool privateFile)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content + Environment.NewLine);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(temp, privateFile
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            catch { }
        }
        File.Move(temp, path, overwrite: true);
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(path, privateFile
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            catch { }
        }
    }

    private ComputerUseStatus Snapshot(DateTimeOffset now)
    {
        var active = IsActive(now);
        return new ComputerUseStatus(
            Active: active,
            Blocked: _blocked,
            SessionId: active ? _sessionId : null,
            Mode: active ? _mode : null,
            Target: active ? _target : null,
            StartedAt: active ? _startedAt : null,
            LastActivityAt: active ? _lastActivityAt : null,
            RevokedAt: _revokedAt,
            RevokeReason: _revokeReason,
            OwnerClientName: _ownerClientName);
    }

    private static AgentRequestContext ResolveOwner(AgentRequestContext? owner)
        => owner ?? AgentRequestContextAccessor.Ambient ?? AgentRequestContext.Local(null);

    private void ExpireOwnerLease_NoLock(DateTimeOffset now)
    {
        if (_ownerRequests.Count != 0 || _ownerLastActivityAt is not { } last || now - last <= _ownerLeaseDuration)
            return;

        ClearOwnerLease_NoLock();
        _sessionId = null;
        _mode = null;
        _target = null;
        _startedAt = null;
        _lastActivityAt = null;
    }

    private void EnsureOwnerLease_NoLock(AgentRequestContext owner, DateTimeOffset now)
    {
        ExpireOwnerLease_NoLock(now);

        if (_ownerClientKey is null)
        {
            _ownerLeaseDuration = TimeSpan.FromSeconds(_runtimeLimits?.Current.Operational?.InteractiveLeaseIdleSeconds ?? OwnerLeaseIdleWindow.TotalSeconds);
            _ownerClientKey = owner.ClientKey;
            _ownerClientName = owner.ClientName;
            _ownerSessionId = owner.ResourceSessionId;
        }
        else if (!IsSameOwner_NoLock(owner))
        {
            var ownerSession = _ownerSessionId is { Length: > 12 } value ? value[..12] : _ownerSessionId ?? "stateless grant";
            throw new InvalidOperationException($"Computer Use is exclusively leased by '{_ownerClientName ?? "another AI client"}' (session {ownerSession}). Wait for the lease to expire or ask the owning client to call computer_use_release.");
        }

        if (_currentRequest.Value is { IsDisposed: false } scope)
            _ownerRequests.Add(scope);
        _ownerLastActivityAt = now;
    }
    private bool IsSameOwner_NoLock(AgentRequestContext owner)
        => string.Equals(_ownerClientKey, owner.ClientKey, StringComparison.Ordinal) &&
           string.Equals(_ownerSessionId, owner.ResourceSessionId, StringComparison.Ordinal);

    private void ClearOwnerLease_NoLock()
    {
        _ownerRequests.Clear();
        _ownerClientKey = null;
        _ownerClientName = null;
        _ownerSessionId = null;
        _ownerLastActivityAt = null;
    }
    private bool IsActive(DateTimeOffset now)
        => !_blocked && _lastActivityAt is { } last && now - last <= ActiveIdleWindow;

    private static string Trim(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";
}
