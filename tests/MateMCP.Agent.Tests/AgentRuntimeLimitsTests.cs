using MateMCP.Agent.Configuration;
using MateMCP.Agent.Context;
using Microsoft.AspNetCore.Http;
using MateMCP.Agent.Relay;
using MateMCP.Agent.Security;

namespace MateMCP.Agent.Tests;

public sealed class AgentRuntimeLimitsTests
{
    [Fact]
    public async Task Concurrent_cancellation_and_release_do_not_deadlock()
    {
        for (var i = 0; i < 100; i++)
        {
            using var gate = new DynamicConcurrencyGate(1);
            using var active = await gate.AcquireAsync(CancellationToken.None);
            using var cts = new CancellationTokenSource();
            var waiting = gate.AcquireAsync(cts.Token);
            await Task.WhenAll(Task.Run(() => cts.Cancel()), Task.Run(() => active.Dispose()))
                .WaitAsync(TimeSpan.FromSeconds(5));
            try { using var granted = await waiting.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            using var next = await gate.AcquireAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Dynamic_concurrency_gate_resizes_without_cancelling_active_work()
    {
        using var gate = new DynamicConcurrencyGate(1);
        using var first = await gate.AcquireAsync(CancellationToken.None);
        var secondTask = gate.AcquireAsync(CancellationToken.None);
        Assert.False(secondTask.IsCompleted);

        gate.UpdateLimit(2);
        using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(1));

        gate.UpdateLimit(1);
        var thirdTask = gate.AcquireAsync(CancellationToken.None);
        Assert.False(thirdTask.IsCompleted);

        first.Dispose();
        Assert.False(thirdTask.IsCompleted);
        second.Dispose();
        using var third = await thirdTask.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Cancelled_concurrency_waiter_does_not_consume_a_future_slot()
    {
        using var gate = new DynamicConcurrencyGate(1);
        using var active = await gate.AcquireAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var cancelled = gate.AcquireAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        active.Dispose();
        using var next = await gate.AcquireAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Agent_concurrency_middleware_applies_to_relayed_requests_as_the_shared_final_gate()
    {
        var provider = new AgentRuntimeLimitsProvider();
        provider.Apply(new AgentRuntimeLimitsSnapshot(
            0,
            new RuntimeLimitValues(1, 16, 300, 8),
            new RuntimeLimitValues(1, 8, 120, 4),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal)));
        using var limiter = new AgentRequestConcurrencyLimiter(provider);
        var accessor = new AgentRequestContextAccessor(new HttpContextAccessor());
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        RequestDelegate next = async _ =>
        {
            Interlocked.Increment(ref entered);
            await releaseFirst.Task;
        };
        var middleware = new AgentRequestConcurrencyMiddleware(next);
        var remote = new AgentRequestContext("mcp_chatgpt", "ChatGPT", "session-a", "request-a", "operation-a", true);
        var firstContext = new DefaultHttpContext();
        firstContext.Request.Path = "/mcp";
        var secondContext = new DefaultHttpContext();
        secondContext.Request.Path = "/mcp";

        using (AgentRequestContextAccessor.PushAmbient(remote))
        {
            var first = middleware.InvokeAsync(firstContext, accessor, limiter);
            Assert.Equal(1, Volatile.Read(ref entered));
            var second = middleware.InvokeAsync(secondContext, accessor, limiter);
            await Task.Delay(50);
            Assert.Equal(1, Volatile.Read(ref entered));

            releaseFirst.SetResult();
            await Task.WhenAll(first, second);
        }

        Assert.Equal(2, Volatile.Read(ref entered));
    }
    [Fact]
    public async Task Local_concurrency_limiter_applies_agent_and_client_caps_and_resizes_live()
    {
        var provider = new AgentRuntimeLimitsProvider();
        provider.Apply(new AgentRuntimeLimitsSnapshot(
            1,
            new RuntimeLimitValues(2, 32, 300, 8),
            new RuntimeLimitValues(1, 16, 120, 4),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal)));
        using var limiter = new AgentRequestConcurrencyLimiter(provider);

        using var chatFirst = await limiter.AcquireAsync("chatgpt-grant", CancellationToken.None);
        var chatSecondTask = limiter.AcquireAsync("chatgpt-grant", CancellationToken.None);
        var geminiTask = limiter.AcquireAsync("gemini-grant", CancellationToken.None);
        using var gemini = await geminiTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(chatSecondTask.IsCompleted);

        provider.Apply(new AgentRuntimeLimitsSnapshot(
            2,
            new RuntimeLimitValues(3, 32, 300, 8),
            new RuntimeLimitValues(2, 16, 120, 4),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal)));
        using var chatSecond = await chatSecondTask.WaitAsync(TimeSpan.FromSeconds(1));
    }
    [Fact]
    public void Rate_limiter_enforces_agent_and_client_windows_and_applies_new_limits_live()
    {
        var provider = new AgentRuntimeLimitsProvider();
        provider.Apply(new AgentRuntimeLimitsSnapshot(
            1,
            new RuntimeLimitValues(8, 32, 3, 8),
            new RuntimeLimitValues(4, 16, 1, 2),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal)));
        var limiter = new AgentRequestRateLimiter(provider);

        Assert.True(limiter.TryAcquire("chatgpt-grant", out _, out _));
        Assert.False(limiter.TryAcquire("chatgpt-grant", out _, out var clientExceeded));
        Assert.True(clientExceeded);
        Assert.True(limiter.TryAcquire("gemini-grant", out _, out _));
        Assert.True(limiter.TryAcquire("third-grant", out _, out _));
        Assert.False(limiter.TryAcquire("fourth-grant", out _, out var agentExceeded));
        Assert.False(agentExceeded);

        provider.Apply(new AgentRuntimeLimitsSnapshot(
            2,
            new RuntimeLimitValues(8, 32, 4, 8),
            new RuntimeLimitValues(4, 16, 2, 2),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal)));
        Assert.True(limiter.TryAcquire("chatgpt-grant", out _, out _));
    }

    [Fact]
    public void Initial_version_zero_snapshot_is_applied_once()
    {
        var provider = new AgentRuntimeLimitsProvider();
        var snapshot = new AgentRuntimeLimitsSnapshot(
            0,
            new RuntimeLimitValues(12, 64, 300, 8),
            new RuntimeLimitValues(8, 32, 120, 4),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal));

        Assert.True(provider.Apply(snapshot));
        Assert.False(provider.Apply(snapshot));
        Assert.Equal(12, provider.Current.Agent.MaxConcurrentRequests);
    }
    [Fact]
    public void Rate_limiter_bounds_tracked_client_windows()
    {
        var provider = new AgentRuntimeLimitsProvider();
        provider.Apply(new AgentRuntimeLimitsSnapshot(
            1,
            new RuntimeLimitValues(16, 64, 10_000, 8),
            new RuntimeLimitValues(8, 32, 10_000, 4),
            new Dictionary<string, RuntimeLimitValues>(StringComparer.Ordinal)));
        var limiter = new AgentRequestRateLimiter(provider);

        for (var i = 0; i < 4096; i++)
            Assert.True(limiter.TryAcquire($"grant-{i}", out _, out _));

        Assert.False(limiter.TryAcquire("grant-overflow", out var retryAfter, out var clientExceeded));
        Assert.True(clientExceeded);
        Assert.Equal(60, retryAfter.TotalSeconds);
        Assert.True(limiter.TryAcquire("grant-0", out _, out _));
    }
    [Fact]
    public void Older_runtime_limit_snapshots_are_ignored()
    {
        var provider = new AgentRuntimeLimitsProvider();
        Assert.True(provider.Apply(new AgentRuntimeLimitsSnapshot(
            2, new RuntimeLimitValues(10, 40, 400, 10),
            new RuntimeLimitValues(5, 20, 200, 5),
            new Dictionary<string, RuntimeLimitValues>())));
        Assert.False(provider.Apply(new AgentRuntimeLimitsSnapshot(
            1, new RuntimeLimitValues(1, 1, 1, 1),
            new RuntimeLimitValues(1, 1, 1, 1),
            new Dictionary<string, RuntimeLimitValues>())));
        Assert.Equal(10, provider.Current.Agent.MaxConcurrentRequests);
    }
}