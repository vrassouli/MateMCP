using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class MacOSAppSandboxWorkerSessionTests
{
    private static string? WorkerBundlePath =>
        Environment.GetEnvironmentVariable("MATEMCP_CODEMODE_WORKER_APP_PATH");

    [Fact]
    public async Task Signed_app_sandbox_worker_executes_through_the_host_supervisor()
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(WorkerBundlePath))
            return;

        var session = MacOSAppSandboxWorkerSession.Start(WorkerBundlePath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var result = await new CodeModeWorkerSupervisor().ExecuteAsync(
            session,
            "return 42;",
            "[{\"name\":\"project_list\"}]",
            (_, _, _) => throw new InvalidOperationException("No host tool calls are expected."),
            (_, _) => throw new InvalidOperationException("No host batch calls are expected."),
            (_, _) => Task.CompletedTask,
            timeout.Token);

        Assert.Equal("42", result);
    }

    [Fact]
    public async Task Signed_app_sandbox_worker_is_killed_when_the_host_cancels_execution()
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(WorkerBundlePath))
            return;

        var session = MacOSAppSandboxWorkerSession.Start(WorkerBundlePath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        var execution = new CodeModeWorkerSupervisor().ExecuteAsync(
            session,
            "while (true) { }",
            "[{\"name\":\"project_list\"}]",
            (_, _, _) => throw new InvalidOperationException("No host tool calls are expected."),
            (_, _) => throw new InvalidOperationException("No host batch calls are expected."),
            (_, _) => Task.CompletedTask,
            cancellation.Token);

        await Task.Delay(200, timeout.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
    }

    [Fact]
    public void Missing_worker_bundle_fails_closed()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var missingBundle = Path.Combine(Path.GetTempPath(), $"matemcp-missing-worker-{Guid.NewGuid():N}.app");
        Assert.Throws<FileNotFoundException>(() => MacOSAppSandboxWorkerSession.Start(missingBundle));
    }
}
