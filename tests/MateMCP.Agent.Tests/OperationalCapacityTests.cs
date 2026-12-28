using MateMCP.Agent.Configuration;
using MateMCP.Agent.Security;
using MateMCP.Agent.Tools;
using Microsoft.AspNetCore.Http;

namespace MateMCP.Agent.Tests;

public sealed class OperationalCapacityTests
{
    private static AgentRuntimeLimitsSnapshot Snapshot(long version, int executions, int bodyLimit = 65536) =>
        new(version, new(16, 64, 300, 8), new(8, 32, 120, 4), new(),
            new AgentOperationalLimits(MaxCodeModeExecutions: executions, MaxMcpRequestBytes: bodyLimit));

    [Fact]
    public async Task Code_Mode_admission_resizes_without_interrupting_active_work()
    {
        var provider = new AgentRuntimeLimitsProvider();
        provider.Apply(Snapshot(1, 2));
        using var admission = new CodeModeAdmission(provider);
        using var first = await admission.AcquireAsync(CancellationToken.None);
        using var second = await admission.AcquireAsync(CancellationToken.None);
        provider.Apply(Snapshot(2, 1));
        var waiting = admission.AcquireAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        first.Dispose();
        Assert.False(waiting.IsCompleted);
        provider.Apply(Snapshot(3, 2));
        using var third = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        var fourth = admission.AcquireAsync(CancellationToken.None);
        Assert.False(fourth.IsCompleted);
        second.Dispose();
        using var fourthLease = await fourth.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Mcp_payload_limit_changes_live()
    {
        var provider = new AgentRuntimeLimitsProvider();
        provider.Apply(Snapshot(1, 2));
        var calls = 0;
        var middleware = new AgentMcpBodyLimitMiddleware(_ => { calls++; return Task.CompletedTask; });
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.ContentLength = 65537;
        await middleware.InvokeAsync(context, provider);
        Assert.Equal(413, context.Response.StatusCode);
        Assert.Equal(0, calls);

        provider.Apply(Snapshot(2, 2, 131072));
        context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.ContentLength = 65537;
        await middleware.InvokeAsync(context, provider);
        Assert.Equal(1, calls);
    }
}