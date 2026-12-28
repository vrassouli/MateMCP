using System.Text.Json;
using MateMCP.Agent.Desktop;
using MateMCP.Agent.Context;
using MateMCP.Agent.Configuration;

namespace MateMCP.Agent.Tests;

public sealed class ComputerUseSessionManagerTests
{
    [Fact]
    public void Active_operation_prevents_expiration_and_new_leases_use_updated_duration()
    {
        using var temp = new TempComputerUseDirectory();
        var clock = new TestClock();
        var manager = new ComputerUseSessionManager(temp.Path, clock);
        var provider = new AgentRuntimeLimitsProvider();
        manager.ConfigureRuntimeLimits(provider);
        provider.Apply(new AgentRuntimeLimitsSnapshot(1, new(16, 64, 300, 8), new(8, 32, 120, 4), new(),
            new AgentOperationalLimits(InteractiveLeaseIdleSeconds: 60)));
        var a = new AgentRequestContext("client-a", "A", "session-a", "request-a", "op-a", true);
        var b = new AgentRequestContext("client-b", "B", "session-b", "request-b", "op-b", true);

        using (manager.BeginRequestScope())
        {
            manager.EnsureAvailable(a);
            clock.Advance(TimeSpan.FromSeconds(120));
            Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable(b));
            provider.Apply(new AgentRuntimeLimitsSnapshot(2, new(16, 64, 300, 8), new(8, 32, 120, 4), new(),
                new AgentOperationalLimits(InteractiveLeaseIdleSeconds: 180)));
        }

        clock.Advance(TimeSpan.FromSeconds(61));
        manager.EnsureAvailable(b);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable(a));
        clock.Advance(TimeSpan.FromSeconds(120));
        manager.EnsureAvailable(a);
    }

    [Fact]
    public void Stateless_relay_lease_continues_for_grant_and_rejects_other_grants_and_explicit_sessions()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        var first = new AgentRequestContext("mcp_chatgpt", "ChatGPT", "relay-stateless-" + Guid.NewGuid().ToString("N"), "r1", "op1", true, HasVerifiedGrant: true);
        var next = first with { SessionId = "relay-stateless-" + Guid.NewGuid().ToString("N"), RequestId = "r2", OperationId = "op2" };
        var otherGrant = next with { ClientKey = "mcp_gemini" };
        var explicitSession = next with { SessionId = "explicit-session" };

        var opened = manager.Touch("browser", "open", first);
        Assert.Equal(opened.SessionId, manager.Touch("browser", "snapshot", next).SessionId);
        Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable(otherGrant));
        Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable(explicitSession));
        Assert.Throws<UnauthorizedAccessException>(() => manager.Release(otherGrant));
        manager.Release(next);
        manager.EnsureAvailable(otherGrant);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    [Fact]
    public void Touch_starts_a_visible_session_and_persists_status()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();

        var status = manager.Touch("view", "Main display");

        Assert.True(status.Active);
        Assert.False(status.Blocked);
        Assert.False(string.IsNullOrWhiteSpace(status.SessionId));
        Assert.Equal("view", status.Mode);
        Assert.Equal("Main display", status.Target);
        Assert.NotNull(status.StartedAt);
        Assert.NotNull(status.LastActivityAt);
        Assert.True(File.Exists(Path.Combine(temp.Path, ComputerUseSessionManager.StatusFileName)));
        Assert.True(File.Exists(Path.Combine(temp.Path, ComputerUseSessionManager.IndicatorFileName)));
    }

    [Fact]
    public void Public_indicator_does_not_expose_session_or_target_details()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        var owner = new AgentRequestContext("mcp_chatgpt", "ChatGPT", "session-private-123", "request-1", "operation-1", true);
        using (AgentRequestContextAccessor.PushAmbient(owner))
            manager.Touch("input", "Activate private window title");

        var json = File.ReadAllText(Path.Combine(temp.Path, ComputerUseSessionManager.IndicatorFileName));
        using var document = JsonDocument.Parse(json);

        Assert.False(document.RootElement.TryGetProperty("sessionId", out _));
        Assert.False(document.RootElement.TryGetProperty("target", out _));
        Assert.False(document.RootElement.TryGetProperty("revokeReason", out _));
        Assert.Equal("input", document.RootElement.GetProperty("mode").GetString());
        Assert.Equal("ChatGPT", document.RootElement.GetProperty("ownerClientName").GetString());
        Assert.False(document.RootElement.TryGetProperty("ownerSessionId", out _));
        Assert.False(document.RootElement.TryGetProperty("ownerClientKey", out _));
    }

    [Fact]
    public void Consecutive_actions_share_the_current_session()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        var first = manager.Touch("view", "window list");
        var second = manager.Touch("input", "left click");

        Assert.Equal(first.SessionId, second.SessionId);
        Assert.Equal(first.StartedAt, second.StartedAt);
        Assert.Equal("input", second.Mode);
        Assert.Equal("left click", second.Target);
    }

    [Fact]
    public void Stop_revokes_and_blocks_future_actions()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        manager.Touch("input", "click");

        var stopped = manager.Stop();

        Assert.False(stopped.Active);
        Assert.True(stopped.Blocked);
        Assert.NotNull(stopped.RevokedAt);
        Assert.True(File.Exists(Path.Combine(temp.Path, ComputerUseSessionManager.StopFileName)));
        Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable());
        Assert.Throws<InvalidOperationException>(() => manager.Touch("view", "screen"));
    }

    [Fact]
    public void External_stop_sentinel_is_observed_before_the_next_action()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        manager.Touch("view", "screen");
        File.WriteAllText(Path.Combine(temp.Path, ComputerUseSessionManager.StopFileName), "local stop");

        Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable());
        var status = manager.GetStatus();
        Assert.True(status.Blocked);
        Assert.False(status.Active);
        Assert.Equal("Stopped from local Companion.", status.RevokeReason);
    }

    [Fact]
    public void Removing_external_stop_sentinel_resumes_without_restoring_old_session()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        var previous = manager.Touch("view", "screen");
        File.WriteAllText(Path.Combine(temp.Path, ComputerUseSessionManager.StopFileName), "local stop");
        Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable());

        File.Delete(Path.Combine(temp.Path, ComputerUseSessionManager.StopFileName));
        manager.EnsureAvailable();
        var resumed = manager.GetStatus();

        Assert.False(resumed.Blocked);
        Assert.False(resumed.Active);
        Assert.Null(resumed.SessionId);
        var next = manager.Touch("view", "screen");
        Assert.NotEqual(previous.SessionId, next.SessionId);
    }

    [Fact]
    public void Resume_does_not_silently_restore_the_old_session()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        var previous = manager.Touch("view", "screen");
        manager.Stop();

        var resumed = manager.Resume();

        Assert.False(resumed.Active);
        Assert.False(resumed.Blocked);
        Assert.Null(resumed.SessionId);
        Assert.False(File.Exists(Path.Combine(temp.Path, ComputerUseSessionManager.StopFileName)));
        manager.EnsureAvailable();
        var next = manager.Touch("view", "screen");
        Assert.NotEqual(previous.SessionId, next.SessionId);
    }

    [Fact]
    public void Long_targets_are_bounded_in_status()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        var status = manager.Touch("input", new string('x', 500));
        Assert.NotNull(status.Target);
        Assert.True(status.Target!.Length <= 161);
    }

    [Fact]
    public void Exclusive_lease_is_scoped_to_oauth_client_and_session_and_can_be_released()
    {
        using var temp = new TempComputerUseDirectory();
        var manager = temp.CreateManager();
        var chatGpt = new AgentRequestContext("mcp_chatgpt", "ChatGPT", "chat-session-1", "request-1", "operation-1", true);
        var chatGptSecondSession = new AgentRequestContext("mcp_chatgpt", "ChatGPT", "chat-session-2", "request-2", "operation-2", true);
        var gemini = new AgentRequestContext("mcp_gemini", "Gemini", "gemini-session-1", "request-3", "operation-3", true);

        using (AgentRequestContextAccessor.PushAmbient(chatGpt))
        {
            manager.EnsureAvailable();
            var status = manager.Touch("browser-navigation", "https://example.com");
            Assert.Equal("ChatGPT", status.OwnerClientName);
        }

        using (AgentRequestContextAccessor.PushAmbient(chatGptSecondSession))
            Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable());

        using (AgentRequestContextAccessor.PushAmbient(gemini))
        {
            var conflict = Assert.Throws<InvalidOperationException>(() => manager.EnsureAvailable());
            Assert.Contains("ChatGPT", conflict.Message, StringComparison.Ordinal);
            Assert.Throws<UnauthorizedAccessException>(() => manager.Release());
        }

        using (AgentRequestContextAccessor.PushAmbient(chatGpt))
            manager.Release();

        using (AgentRequestContextAccessor.PushAmbient(gemini))
        {
            manager.EnsureAvailable();
            var status = manager.Touch("desktop-input", "left click");
            Assert.Equal("Gemini", status.OwnerClientName);
        }
    }
    private sealed class TempComputerUseDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "matemcp-computer-use-tests", Guid.NewGuid().ToString("n"));

        public TempComputerUseDirectory() => Directory.CreateDirectory(Path);

        public ComputerUseSessionManager CreateManager() => new(Path);

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}
