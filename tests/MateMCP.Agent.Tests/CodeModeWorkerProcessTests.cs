using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class CodeModeWorkerProcessTests
{
    [Fact]
    public async Task Worker_process_executes_script_and_host_supervisor_dispatches_tool_calls()
    {
        var agentAssembly = typeof(CodeModeScriptRuntime).Assembly.Location;
        var session = CreateSession(agentAssembly, out var process);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            var toolInvoked = false;
            string? includedResult = null;
            var toolResult = JsonSerializer.Serialize(new
            {
                id = "call-2",
                name = "project_list",
                isError = false,
                text = "hello from host",
                contentBlocks = 1,
                imageBlocks = 0
            });

            var result = await new CodeModeWorkerSupervisor().ExecuteAsync(
                session,
                """
                    const toolCatalog = tools.list();
                    if (toolCatalog.length !== 1 || toolCatalog[0].name !== "project_list") {
                        throw new Error("Unexpected worker catalog.");
                    }
                    const result = tools.call("project_list", {});
                    tools.include(result.id);
                    return result.text;
                    """,
                """[{"name":"project_list","description":"List projects","inputSchema":{"type":"object"}}]""",
                (name, argumentsJson, _) =>
                {
                    Assert.Equal("project_list", name);
                    Assert.Equal("{}", argumentsJson);
                    toolInvoked = true;
                    return Task.FromResult(toolResult);
                },
                (_, _) => throw new InvalidOperationException("Unexpected batch invocation."),
                (callId, _) =>
                {
                    includedResult = callId;
                    return Task.CompletedTask;
                },
                timeout.Token);

            Assert.Equal("\"hello from host\"", result);
            Assert.True(toolInvoked);
            Assert.Equal("call-2", includedResult);

            if (process is not null)
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, process.ExitCode);
                Assert.Equal(string.Empty, await process.StandardError.ReadToEndAsync(timeout.Token));
            }
        }
        finally
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task Worker_process_observes_cancelled_message_during_javascript_execution()
    {
        var agentAssembly = typeof(CodeModeScriptRuntime).Assembly.Location;
        using var process = Process.Start(CreateWorkerStartInfo(agentAssembly));
        Assert.NotNull(process);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var input = process.StandardInput.BaseStream;
            var output = process.StandardOutput.BaseStream;
            var execute = CodeModeWorkerProtocol.SerializeMessage(
                "execute",
                11,
                new
                {
                    source = "while (true) { }",
                    catalogJson = """[{"name":"project_list"}]"""
                });
            await CodeModeWorkerProtocol.WriteFrameAsync(input, execute, timeout.Token);

            var cancelled = CodeModeWorkerProtocol.SerializeMessage(
                "cancelled",
                11,
                new { reason = "test" });
            await CodeModeWorkerProtocol.WriteFrameAsync(input, cancelled, timeout.Token);

            var failedFrame = await CodeModeWorkerProtocol.ReadFrameAsync(output, cancellationToken: timeout.Token);
            Assert.NotNull(failedFrame);
            var failed = CodeModeWorkerProtocol.DeserializeMessage(failedFrame);
            Assert.Equal("failed", failed.Type);
            Assert.Equal("cancelled", failed.Payload.GetProperty("category").GetString());

            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(3, process.ExitCode);
            Assert.Equal(string.Empty, await process.StandardError.ReadToEndAsync(timeout.Token));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task Worker_process_parallel_batch_accepts_omitted_arguments_and_dispatches_via_supervisor()
    {
        var agentAssembly = typeof(CodeModeScriptRuntime).Assembly.Location;
        var session = CreateSession(agentAssembly, out var process);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var batchInvoked = false;

        try
        {
            var result = await new CodeModeWorkerSupervisor().ExecuteAsync(
                session,
                """
                    const results = tools.parallel([
                        { name: "project_list" },
                        { name: "project_list", arguments: {} }
                    ]);
                    return results.map(item => item.text);
                    """,
                """[{"name":"project_list","description":"List projects","inputSchema":{"type":"object"}}]""",
                (_, _, _) => throw new InvalidOperationException("Unexpected single tool invocation."),
                (operationsJson, cancellationToken) =>
                {
                    using var operations = JsonDocument.Parse(operationsJson);
                    Assert.Equal(JsonValueKind.Array, operations.RootElement.ValueKind);
                    Assert.Equal(2, operations.RootElement.GetArrayLength());
                    Assert.False(operations.RootElement[0].TryGetProperty("arguments", out var omittedArguments));
                    Assert.True(operations.RootElement[1].TryGetProperty("arguments", out var suppliedArguments));
                    batchInvoked = true;

                    var results = operations.RootElement.EnumerateArray().Select((_, index) =>
                        new
                        {
                            id = $"call-{index + 1}",
                            name = "project_list",
                            isError = false,
                            text = $"result-{index + 1}",
                            contentBlocks = 1,
                            imageBlocks = 0
                        });
                    return Task.FromResult(JsonSerializer.Serialize(results));
                },
                (_, _) => Task.CompletedTask,
                timeout.Token);

            Assert.True(batchInvoked);
            Assert.Equal("""["result-1","result-2"]""", result);

            if (process is not null)
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, process.ExitCode);
            }
        }
        finally
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task Worker_process_cannot_dispatch_a_tool_outside_its_catalog()
    {
        var agentAssembly = typeof(CodeModeScriptRuntime).Assembly.Location;
        var session = CreateSession(agentAssembly, out var process);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var hostCallbackInvoked = false;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new CodeModeWorkerSupervisor().ExecuteAsync(
                session,
                """tools.call("shell_exec", {})""",
                """[{"name":"project_list"}]""",
                (_, _, _) =>
                {
                    hostCallbackInvoked = true;
                    return Task.FromResult("{}");
                },
                (_, _) => Task.FromResult("[]"),
                (_, _) => Task.CompletedTask,
                timeout.Token));

        Assert.False(hostCallbackInvoked);
        if (process is not null)
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
    }

    [Fact]
    public async Task Worker_process_is_terminated_when_host_cancels_javascript_execution()
    {
        var agentAssembly = typeof(CodeModeScriptRuntime).Assembly.Location;
        var session = CreateSession(agentAssembly, out var process);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        try
        {
            var execution = new CodeModeWorkerSupervisor().ExecuteAsync(
                session,
                "while (true) { }",
                """[{"name":"project_list"}]""",
                (_, _, _) => Task.FromResult(string.Empty),
                (_, _) => Task.FromResult(string.Empty),
                (_, _) => Task.CompletedTask,
                cancellation.Token);

            await Task.Delay(100, timeout.Token);
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);

            if (process is not null)
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.NotEqual(0, process.ExitCode);
            }
        }
        finally
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task Worker_process_cancels_an_in_flight_host_tool_invocation()
    {
        var agentAssembly = typeof(CodeModeScriptRuntime).Assembly.Location;
        var session = CreateSession(agentAssembly, out var process);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var invocationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostObservedCancellation = false;

        try
        {
            var execution = new CodeModeWorkerSupervisor().ExecuteAsync(
                session,
                "tools.call('project_list', {}); return 'unreachable';",
                """[{"name":"project_list"}]""",
                async (_, _, token) =>
                {
                    invocationStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        return "{}";
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        hostObservedCancellation = true;
                        throw;
                    }
                },
                (_, _) => Task.FromResult("[]"),
                (_, _) => Task.CompletedTask,
                cancellation.Token);

            await invocationStarted.Task.WaitAsync(timeout.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            Assert.True(hostObservedCancellation, "The in-flight host tool callback did not receive cancellation.");

            if (process is not null)
            {
                await process.WaitForExitAsync(timeout.Token);
                Assert.NotEqual(0, process.ExitCode);
            }
        }
        finally
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Fact]
    public async Task Windows_appcontainer_job_reports_single_process_512_mib_memory_and_50_percent_hard_cpu_cap()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            return;

        var agentAssembly = typeof(CodeModeScriptRuntime).Assembly.Location;
        await using var session = WindowsAppContainerWorkerSession.Start(agentAssembly);
        var limits = session.ReadJobLimits();

        Assert.Equal(1u, limits.ActiveProcessLimit);
        Assert.Equal(512UL * 1024 * 1024, limits.ProcessMemoryLimitBytes);
        Assert.Equal(512UL * 1024 * 1024, limits.JobMemoryLimitBytes);
        Assert.Equal(50u, limits.CpuRatePercent);
        Assert.True(limits.CpuHardCapEnabled);
    }

    [Fact]
    public async Task Windows_appcontainer_denies_profile_files_network_child_process_and_parent_environment()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            return;

        var repositoryRoot = FindRepositoryRoot(AppContext.BaseDirectory);
        var outputDirectory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var configuration = outputDirectory.Parent?.Name
            ?? throw new InvalidOperationException("Could not determine the test build configuration directory.");
        var probeAssembly = Path.Combine(
            repositoryRoot,
            "tests",
            "MateMCP.Agent.AppContainerProbe",
            "bin",
            configuration,
            "net10.0",
            "MateMCP.Agent.AppContainerProbe.dll");
        Assert.True(File.Exists(probeAssembly), $"AppContainer probe assembly was not built: {probeAssembly}");

        var markerPath = Path.Combine(Path.GetTempPath(), $"matemcp-appcontainer-{Guid.NewGuid():N}.txt");
        var profileRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var profileMarkerPath = Path.Combine(profileRoot, $"matemcp-appcontainer-profile-{Guid.NewGuid():N}.txt");
        var projectMarkerPath = Path.Combine(repositoryRoot, $"matemcp-appcontainer-project-{Guid.NewGuid():N}.txt");
        var inheritedHandleProbePath = Path.Combine(profileRoot, $"matemcp-appcontainer-handle-{Guid.NewGuid():N}.bin");
        await File.WriteAllTextAsync(markerPath, Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(profileMarkerPath, Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(projectMarkerPath, Guid.NewGuid().ToString("N"));
        using var inheritedHandleFile = new FileStream(
            inheritedHandleProbePath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None);
        var inheritedHandle = inheritedHandleFile.SafeFileHandle.DangerousGetHandle();
        if (!TestNative.SetHandleInformation(inheritedHandle, 1, 1))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var udpListener = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var udpPort = ((System.Net.IPEndPoint)udpListener.Client.LocalEndPoint!).Port;

        const string secretVariable = "MATEMCP_PARENT_SECRET_PROBE";
        var previousSecret = Environment.GetEnvironmentVariable(secretVariable);
        Environment.SetEnvironmentVariable(secretVariable, Guid.NewGuid().ToString("N"));

        WindowsAppContainerWorkerSession? session = null;
        try
        {
            session = WindowsAppContainerWorkerSession.Start(
                probeAssembly,
                [
                    "--probe", markerPath, profileMarkerPath, projectMarkerPath,
                    port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    udpPort.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ]);
            Assert.True(session.IsAppContainerProcess);
            Assert.Equal(0, session.CapabilityCount);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var reader = new StreamReader(session.WorkerToHost, leaveOpen: true);
            string? output;
            try
            {
                output = await reader.ReadLineAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("AppContainer probe did not return its result line before the timeout.");
            }
            Assert.False(string.IsNullOrWhiteSpace(output), "AppContainer probe did not return a result.");

            using var result = JsonDocument.Parse(output);
            var root = result.RootElement;
            Assert.True(root.GetProperty("tempFileReadDenied").GetBoolean(), "AppContainer could read a file in the parent temp directory.");
            Assert.True(root.GetProperty("profileFileReadDenied").GetBoolean(), "AppContainer could read a file in the parent user profile.");
            Assert.True(root.GetProperty("projectFileReadDenied").GetBoolean(), "AppContainer could read a file in the repository/project root.");
            Assert.True(root.GetProperty("tempFileWriteDenied").GetBoolean(), "AppContainer could write into the parent temp directory.");
            Assert.True(root.GetProperty("profileFileWriteDenied").GetBoolean(), "AppContainer could write into the parent user profile.");
            Assert.True(root.GetProperty("projectFileWriteDenied").GetBoolean(), "AppContainer could write into the repository/project root.");
            Assert.True(root.GetProperty("networkDenied").GetBoolean(), "AppContainer could connect to a loopback TCP listener.");
            var udpPacketReceived = false;
            using (var udpTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                try
                {
                    _ = await udpListener.ReceiveAsync(udpTimeout.Token);
                    udpPacketReceived = true;
                }
                catch (OperationCanceledException)
                {
                    // No datagram reached the loopback listener after the probe completed.
                }
            }
            Assert.False(udpPacketReceived,
                $"AppContainer UDP traffic reached the parent loopback listener (socket send denied: {root.GetProperty("udpSendDenied").GetBoolean()}).");
            Assert.True(root.GetProperty("childProcessDenied").GetBoolean(), "AppContainer worker could create a child process.");
            Assert.True(root.GetProperty("parentSecretAbsent").GetBoolean(), "AppContainer worker inherited a parent-only environment value.");
            // Release the parent copy while the Worker remains alive waiting on stdin.
            // An inherited copy would retain the original FileShare.None lock.
            inheritedHandleFile.Dispose();
            var sentinelReopenedExclusively = false;
            try
            {
                using var reopened = new FileStream(
                    inheritedHandleProbePath,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None);
                sentinelReopenedExclusively = true;
            }
            catch (IOException)
            {
                // The Worker still owns the inherited handle.
            }
            Assert.True(sentinelReopenedExclusively,
                "AppContainer worker inherited an inheritable file handle outside the explicit allow-list.");

            using (var releaseWriter = new StreamWriter(session.HostToWorker, leaveOpen: true) { AutoFlush = true })
                await releaseWriter.WriteLineAsync("release");
        }
        finally
        {
            if (session is not null)
                await session.DisposeAsync();
            inheritedHandleFile.Dispose();
            Environment.SetEnvironmentVariable(secretVariable, previousSecret);
            listener.Stop();
            File.Delete(markerPath);
            File.Delete(profileMarkerPath);
            File.Delete(projectMarkerPath);
            File.Delete(inheritedHandleProbePath);
        }
    }

    private static string FindRepositoryRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "MateMCP.slnx")))
                return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate the MateMCP solution root from the test output directory.");
    }

    private static ICodeModeWorkerSession CreateSession(string agentAssembly, out Process? process)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
        {
            var appContainerSession = WindowsAppContainerWorkerSession.Start(agentAssembly);
            Assert.True(appContainerSession.IsAppContainerProcess);
            Assert.Equal(0, appContainerSession.CapabilityCount);
            process = null;
            return appContainerSession;
        }

        process = Process.Start(CreateWorkerStartInfo(agentAssembly));
        Assert.NotNull(process);
        return new TestProcessSession(process);
    }

    private static ProcessStartInfo CreateWorkerStartInfo(string agentAssembly)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = Path.GetDirectoryName(agentAssembly)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(agentAssembly);
        startInfo.ArgumentList.Add("--codemode-worker");
        if (OperatingSystem.IsMacOS())
        {
            // The generic process-session tests exercise the same worker entrypoint
            // without App Sandbox. Supply the same runtime cap so macOS resource-limit
            // initialization is covered there as well.
            startInfo.Environment["DOTNET_GCHeapHardLimit"] = MacOSCodeModeWorkerLimits.GcHeapHardLimitHex;
            startInfo.Environment["DOTNET_GCConserveMemory"] = "9";
        }
        return startInfo;
    }

    private static class TestNative
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
    }

    private sealed class TestProcessSession(Process process) : ICodeModeWorkerSession
    {
        public Stream HostToWorker => process.StandardInput.BaseStream;
        public Stream WorkerToHost => process.StandardOutput.BaseStream;

        public async Task KillAsync()
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { process.StandardInput.Close(); }
            catch (IOException) { }

            if (!process.HasExited)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { await KillAsync(); }
            }
        }
    }
}
