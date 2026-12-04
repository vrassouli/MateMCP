using System.Runtime.InteropServices;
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
        Assert.Equal(session.ProcessId, getpgid(session.ProcessId));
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

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int getpgid(int processId);

    [Fact]
    public async Task Cancelling_worker_kills_its_sandboxed_process_group()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var root = Path.Combine(Path.GetTempPath(), $"matemcp-process-group-{Guid.NewGuid():N}");
        var bundle = Path.Combine(root, MacOSAppSandboxWorkerSession.WorkerBundleName);
        var executableDirectory = Path.Combine(bundle, "Contents", "MacOS");
        var executablePath = Path.Combine(executableDirectory, MacOSAppSandboxWorkerSession.WorkerExecutableName);
        Directory.CreateDirectory(executableDirectory);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(bundle, "Contents", "Info.plist"), """
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>CFBundleIdentifier</key><string>com.matemcp.agent.codemode.worker</string>
                  <key>CFBundleExecutable</key><string>MateMCP.CodeModeWorker</string>
                  <key>CFBundlePackageType</key><string>APPL</string>
                </dict></plist>
                """);
            var sourcePath = Path.Combine(root, "worker.c");
            await File.WriteAllTextAsync(sourcePath, """
                #include <spawn.h>
                #include <stdio.h>
                #include <unistd.h>
                extern char **environ;
                int main(void) {
                    if (setpgid(0, 0) != 0) return 20;
                    pid_t child = 0;
                    char *const args[] = { "/bin/sleep", "60", NULL };
                    if (posix_spawn(&child, "/bin/sleep", NULL, NULL, args, environ) != 0) return 21;
                    printf("%d\n", child);
                    fflush(stdout);
                    for (;;) pause();
                }
                """);
            await RunToolAsync("/usr/bin/clang", sourcePath, "-o", executablePath);

            var entitlementsPath = Path.Combine(root, "entitlements.plist");
            await File.WriteAllTextAsync(entitlementsPath, """
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>com.apple.security.app-sandbox</key><true/>
                  <key>com.apple.security.cs.allow-jit</key><true/>
                </dict></plist>
                """);
            await RunToolAsync("/usr/bin/codesign", "--force", "--sign", "-", "--options", "runtime", "--entitlements", entitlementsPath, bundle);
            await RunToolAsync("/usr/bin/codesign", "--verify", "--deep", "--strict", bundle);

            await using var session = MacOSAppSandboxWorkerSession.Start(bundle);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(session.WorkerToHost, leaveOpen: true);
            var childText = await reader.ReadLineAsync(timeout.Token);
            Assert.True(int.TryParse(childText, out var childPid), $"Worker did not report its child PID: {childText}");
            Assert.Equal(session.ProcessId, getpgid(childPid));

            await session.KillAsync();
            Assert.True(await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(5)),
                $"Sandboxed descendant process {childPid} survived Worker process-group termination.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task RunToolAsync(string executable, params string[] arguments)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {Path.GetFileName(executable)}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        Assert.True(process.ExitCode == 0, $"{Path.GetFileName(executable)} failed: {error} {output}");
    }

    private static async Task<bool> WaitForProcessExitAsync(int processId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (kill(processId, 0) != 0 && Marshal.GetLastPInvokeError() == 3)
                return true;
            await Task.Delay(50);
        }
        return kill(processId, 0) != 0 && Marshal.GetLastPInvokeError() == 3;
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "kill", SetLastError = true)]
    private static extern int kill(int processId, int signal);

    [Fact]
    public void Missing_worker_bundle_fails_closed()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var missingBundle = Path.Combine(Path.GetTempPath(), $"matemcp-missing-worker-{Guid.NewGuid():N}.app");
        Assert.Throws<FileNotFoundException>(() => MacOSAppSandboxWorkerSession.Start(missingBundle));
    }
}
