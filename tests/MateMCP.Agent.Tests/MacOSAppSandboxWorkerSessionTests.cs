using System.Net;
using System.Net.Sockets;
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

        // RLIMIT_NPROC is process-scoped: the host Agent can still start its own helpers.
        using var hostChild = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/true")
        {
            UseShellExecute = false
        });
        Assert.NotNull(hostChild);
        await hostChild.WaitForExitAsync(timeout.Token);
        Assert.Equal(0, hostChild.ExitCode);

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
    public async Task Signed_app_sandbox_worker_fails_closed_when_script_memory_limit_is_exceeded()
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(WorkerBundlePath))
            return;

        var session = MacOSAppSandboxWorkerSession.Start(WorkerBundlePath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var exception = await Record.ExceptionAsync(() => new CodeModeWorkerSupervisor().ExecuteAsync(
            session,
            "const values = []; let value = 'x'; for (let i = 0; i < 30; i++) { value += value; values.push(value); } return values.length;",
            "[{\"name\":\"project_list\"}]",
            (_, _, _) => throw new InvalidOperationException("No host tool calls are expected."),
            (_, _) => throw new InvalidOperationException("No host batch calls are expected."),
            (_, _) => Task.CompletedTask,
            timeout.Token));

        Assert.NotNull(exception);
        Assert.True(
            exception is CodeModeWorkerException or EndOfStreamException,
            $"Expected the Worker to fail closed on managed-memory exhaustion, but received {exception.GetType().Name}: {exception.Message}");

        var recoverySession = MacOSAppSandboxWorkerSession.Start(WorkerBundlePath);
        var recoveryResult = await new CodeModeWorkerSupervisor().ExecuteAsync(
            recoverySession,
            "return 42;",
            "[{\"name\":\"project_list\"}]",
            (_, _, _) => throw new InvalidOperationException("No host tool calls are expected."),
            (_, _) => throw new InvalidOperationException("No host batch calls are expected."),
            (_, _) => Task.CompletedTask,
            timeout.Token);
        Assert.Equal("42", recoveryResult);
    }

    [Theory]
    [InlineData(64, 32)]
    [InlineData(128, 32)]
    [InlineData(192, 32)]
    [InlineData(3328, 3072)]
    public async Task Physical_footprint_monitor_terminates_a_process_that_exceeds_its_budget(
        int allocationMegabytes,
        int budgetMegabytes)
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var root = Path.Combine(Path.GetTempPath(), $"matemcp-footprint-probe-{Guid.NewGuid():N}");
        var bundlePath = Path.Combine(root, MacOSAppSandboxWorkerSession.WorkerBundleName);
        var executableDirectory = Path.Combine(bundlePath, "Contents", "MacOS");
        Directory.CreateDirectory(executableDirectory);
        var sourcePath = Path.Combine(root, "footprint-probe.c");
        var executablePath = Path.Combine(executableDirectory, MacOSAppSandboxWorkerSession.WorkerExecutableName);
        var entitlementsPath = Path.Combine(root, "entitlements.plist");
        await File.WriteAllTextAsync(sourcePath, """
            #include <stdio.h>
            #include <stdlib.h>
            #include <unistd.h>
            int main(int argc, char **argv) {
                puts("ready");
                fflush(stdout);
                char command[16] = {0};
                if (fgets(command, sizeof(command), stdin) == NULL) return 2;
                const size_t megabytes = argc > 1 ? strtoul(argv[1], NULL, 10) : 192UL;
                const size_t size = megabytes * 1024UL * 1024UL;
                volatile unsigned char *memory = malloc(size);
                if (memory == NULL) return 3;
                for (size_t i = 0; i < size; i += 4096) {
                    memory[i] = 1;
                    if (i != 0 && (i % (16UL * 1024UL * 1024UL)) == 0) usleep(1000);
                }
                puts("allocated");
                fflush(stdout);
                for (;;) pause();
            }
            """);

        System.Diagnostics.Process? process = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(bundlePath, "Contents", "Info.plist"), """
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>CFBundleIdentifier</key><string>com.matemcp.agent.codemode.worker</string>
                  <key>CFBundleExecutable</key><string>MateMCP.CodeModeWorker</string>
                  <key>CFBundlePackageType</key><string>APPL</string>
                </dict></plist>
                """);
            await File.WriteAllTextAsync(entitlementsPath, """
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>com.apple.security.app-sandbox</key><true/>
                  <key>com.apple.security.cs.allow-jit</key><true/>
                </dict></plist>
                """);
            await RunToolAsync("/usr/bin/clang", sourcePath, "-o", executablePath);
            await RunToolAsync("/usr/bin/codesign", "--force", "--sign", "-", "--options", "runtime", "--entitlements", entitlementsPath, bundlePath);
            await RunToolAsync("/usr/bin/codesign", "--verify", "--deep", "--strict", bundlePath);
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = executablePath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(allocationMegabytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            process = System.Diagnostics.Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start the physical-footprint probe.");

            using var timeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(allocationMegabytes > 1024 ? 60 : 20));
            Assert.Equal("ready", await process.StandardOutput.ReadLineAsync(timeout.Token));
            var baseline = MacOSWorkerPhysicalFootprintMonitor.ReadPhysicalFootprintBytes(process.Id);
            Assert.True(baseline > 0);

            var budget = budgetMegabytes == 3072
                ? MacOSWorkerPhysicalFootprintMonitor.DefaultMaximumFootprintBytes
                : checked(baseline + (ulong)budgetMegabytes * 1024 * 1024);
            await using var monitor = new MacOSWorkerPhysicalFootprintMonitor(
                process,
                budget,
                async () =>
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(timeout.Token);
                });

            // Let the periodic monitor take at least one baseline sample before the
            // native allocation starts. Without this handshake, the test only measures
            // startup scheduling latency and cannot characterize the sampling interval.
            while (monitor.SampleCount == 0)
                await Task.Delay(1, timeout.Token);

            await process.StandardInput.WriteLineAsync("allocate");
            await process.StandardInput.FlushAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var sampledPeak = monitor.PeakObservedFootprintBytes;
            var sampledOvershoot = sampledPeak > budget ? sampledPeak - budget : 0;
            Console.WriteLine(
                $"[CodeMode footprint stress] allocation={allocationMegabytes}MiB baseline={baseline}B budget={budget}B peakSample={sampledPeak}B observedOvershoot={sampledOvershoot}B samples={monitor.SampleCount}");
            Assert.True(monitor.LimitExceeded, "The physical-footprint watchdog did not terminate the over-budget process.");
            Assert.False(monitor.MonitorFailed);
            Assert.True(monitor.SampleCount > 0, "The watchdog did not record any footprint samples.");
            Assert.True(sampledPeak > budget, "The recorded peak sample did not exceed the configured budget.");
        }
        finally
        {
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                process.Dispose();
            }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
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

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "kill", SetLastError = true)]
    private static extern int kill(int processId, int signal);

    [Fact]
    public async Task Sandboxed_worker_probes_access_and_process_creation_limits()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var root = Path.Combine(Path.GetTempPath(), $"matemcp-process-group-{Guid.NewGuid():N}");
        var bundle = Path.Combine(root, MacOSAppSandboxWorkerSession.WorkerBundleName);
        var executableDirectory = Path.Combine(bundle, "Contents", "MacOS");
        var executablePath = Path.Combine(executableDirectory, MacOSAppSandboxWorkerSession.WorkerExecutableName);
        var hostTempMarker = Path.Combine(root, "host-temp-marker.txt");
        var projectMarker = Path.Combine(AppContext.BaseDirectory, $"matemcp-sandbox-marker-{Guid.NewGuid():N}.txt");
        var unixSocketPath = Path.Combine("/tmp", $"mcp-{Guid.NewGuid():N}.sock");
        var detachedChildPid = 0;
        Directory.CreateDirectory(executableDirectory);
        await File.WriteAllTextAsync(hostTempMarker, "host temp marker");
        await File.WriteAllTextAsync(projectMarker, "project marker");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        var tcpPort = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        using var udpListener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)udpListener.Client.LocalEndPoint!).Port;
        using var unixListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        unixListener.Bind(new UnixDomainSocketEndPoint(unixSocketPath));
        unixListener.Listen(1);

        var hostDnsAvailable = false;
        using (var dnsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            try
            {
                _ = await Dns.GetHostAddressesAsync("example.com", dnsTimeout.Token);
                hostDnsAvailable = true;
            }
            catch (SocketException) { }
            catch (OperationCanceledException) when (dnsTimeout.IsCancellationRequested) { }
        }

        var hostPublicTcpAvailable = false;
        using (var publicTcpTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Parse("1.1.1.1"), 443, publicTcpTimeout.Token);
                hostPublicTcpAvailable = true;
            }
            catch (SocketException) { }
            catch (OperationCanceledException) when (publicTcpTimeout.IsCancellationRequested) { }
        }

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
            var cHostTempMarker = EscapeCString(hostTempMarker);
            var cProjectMarker = EscapeCString(projectMarker);
            var cUnixSocketPath = EscapeCString(unixSocketPath);
            await File.WriteAllTextAsync(sourcePath, $$"""
                #include <spawn.h>
                #include <sys/types.h>
                #include <sys/socket.h>
                #include <sys/un.h>
                #include <sys/wait.h>
                #include <sys/resource.h>
                #include <signal.h>
                #include <netinet/in.h>
                #include <arpa/inet.h>
                #include <netdb.h>
                #include <fcntl.h>
                #include <unistd.h>
                #include <errno.h>
                #include <stdio.h>
                #include <stdlib.h>
                #include <string.h>
                extern char **environ;
                static int file_error(const char *path) {
                    errno = 0; int fd = open(path, O_RDONLY); int error = fd < 0 ? errno : 0;
                    if (fd >= 0) close(fd); return error;
                }
                int main(int argc, char **argv) {
                    if (argc == 2 && strcmp(argv[1], "--setsid-child") == 0) {
                        errno = 0; int sessionId = setsid(); int sessionError = errno;
                        pid_t detachedChild = 0;
                        char *const detachedArgs[] = { "/bin/sleep", "60", NULL };
                        if (posix_spawn(&detachedChild, "/bin/sleep", NULL, NULL, detachedArgs, environ) != 0) return 22;
                        printf("%d;%d;%d\n", sessionId, sessionError, detachedChild);
                        fflush(stdout);
                        return 0;
                    }
                    if (argc != 2 || strcmp(argv[1], "--codemode-worker") != 0 || setpgid(0, 0) != 0) return 20;
                    int tempError = file_error("{{cHostTempMarker}}");
                    int projectError = file_error("{{cProjectMarker}}");
                    struct addrinfo hints = {0}, *addresses = NULL;
                    hints.ai_socktype = SOCK_STREAM;
                    int dnsResult = getaddrinfo("example.com", "443", &hints, &addresses);
                    if (addresses != NULL) freeaddrinfo(addresses);
                    struct sockaddr_in address = {0};
                    address.sin_family = AF_INET; address.sin_port = htons({{tcpPort}});
                    inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
                    int fd = socket(AF_INET, SOCK_STREAM, 0); errno = 0;
                    int result = connect(fd, (struct sockaddr *)&address, sizeof(address));
                    int tcpError = result < 0 ? errno : 0; close(fd);
                    fd = socket(AF_INET, SOCK_DGRAM, 0); address.sin_port = htons({{udpPort}}); errno = 0;
                    result = sendto(fd, "x", 1, 0, (struct sockaddr *)&address, sizeof(address));
                    int udpError = result < 0 ? errno : 0; close(fd);
                    fd = socket(AF_UNIX, SOCK_STREAM, 0); struct sockaddr_un unixAddress = {0};
                    unixAddress.sun_family = AF_UNIX;
                    strncpy(unixAddress.sun_path, "{{cUnixSocketPath}}", sizeof(unixAddress.sun_path) - 1);
                    errno = 0; result = connect(fd, (struct sockaddr *)&unixAddress, sizeof(unixAddress));
                    int unixError = result < 0 ? errno : 0; close(fd);
                    fd = socket(AF_INET, SOCK_STREAM, 0); int flags = fcntl(fd, F_GETFL, 0);
                    fcntl(fd, F_SETFL, flags | O_NONBLOCK);
                    address.sin_port = htons(443); inet_pton(AF_INET, "1.1.1.1", &address.sin_addr);
                    errno = 0; result = connect(fd, (struct sockaddr *)&address, sizeof(address));
                    int publicTcpError = result < 0 ? errno : 0; close(fd);
                    int pipeFds[2]; if (pipe(pipeFds) != 0) return 23;
                    posix_spawn_file_actions_t actions;
                    posix_spawn_file_actions_init(&actions);
                    posix_spawn_file_actions_adddup2(&actions, pipeFds[1], STDOUT_FILENO);
                    posix_spawn_file_actions_addclose(&actions, pipeFds[0]);
                    posix_spawn_file_actions_addclose(&actions, pipeFds[1]);
                    char *const setsidArgs[] = { argv[0], "--setsid-child", NULL };
                    pid_t setsidPid = 0;
                    int spawnError = posix_spawn(&setsidPid, argv[0], &actions, NULL, setsidArgs, environ);
                    posix_spawn_file_actions_destroy(&actions);
                    close(pipeFds[1]);
                    if (spawnError != 0) return 24;
                    char setsidOutput[128] = {0}; read(pipeFds[0], setsidOutput, sizeof(setsidOutput) - 1);
                    close(pipeFds[0]); waitpid(setsidPid, NULL, 0);
                    int sessionId = -1, sessionError = -1, detachedChild = -1;
                    if (sscanf(setsidOutput, "%d;%d;%d", &sessionId, &sessionError, &detachedChild) != 3) return 25;
                    pid_t child = 0; char *const childArgs[] = { "/bin/sleep", "60", NULL };
                    if (posix_spawn(&child, "/bin/sleep", NULL, NULL, childArgs, environ) != 0) return 21;
                    struct rlimit processLimit = { 0, 0 };
                    if (setrlimit(RLIMIT_NPROC, &processLimit) != 0) return 26;
                    pid_t blockedChild = 0;
                    int processSpawnError = posix_spawn(&blockedChild, "/bin/sleep", NULL, NULL, childArgs, environ);
                    if (processSpawnError == 0) { kill(blockedChild, SIGKILL); waitpid(blockedChild, NULL, 0); }
                    printf("%d;%d;%d;%d;%d;%d;%d;%d;%d;%d;%d;%d\n", child, tempError, projectError,
                        dnsResult, tcpError, udpError, unixError, publicTcpError,
                        sessionId, sessionError, detachedChild, processSpawnError);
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
            using var reader = new StreamReader(session.WorkerToHost, leaveOpen: true);
            var line = await reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            var values = line!.Split(';').Select(int.Parse).ToArray();
            Assert.Equal(12, values.Length);
            var childPid = values[0];
            const int eperm = 1;
            Assert.Equal(eperm, values[1]); // host temp file
            Assert.Equal(eperm, values[2]); // project directory file
            if (hostDnsAvailable)
                Assert.NotEqual(0, values[3]); // DNS lookup denied while host lookup succeeds
            Assert.Equal(eperm, values[4]); // loopback TCP
            Assert.Equal(eperm, values[5]); // loopback UDP
            Assert.Equal(eperm, values[6]); // Unix domain socket
            if (hostPublicTcpAvailable)
                Assert.Equal(eperm, values[7]); // public TCP is denied when the host can reach the target
            var detachedSessionId = values[8];
            Assert.Equal(0, values[9]); // a non-leader child can call setsid inside App Sandbox
            detachedChildPid = values[10];
            Assert.Equal(35, values[11]); // RLIMIT_NPROC=0 blocks additional process creation with EAGAIN
            Assert.True(detachedSessionId > 0);
            Assert.Equal(detachedSessionId, getpgid(detachedChildPid));
            Assert.Equal(session.ProcessId, getpgid(childPid));

            await session.KillAsync();
            Assert.True(await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(5)),
                $"Ordinary sandboxed descendant process {childPid} survived Worker process-group termination.");
            Assert.Equal(0, kill(detachedChildPid, 0)); // Detached/reparented child is outside the Worker group.
            _ = kill(detachedChildPid, 9); // Clean up the intentionally escaped test process.
            Assert.True(await WaitForProcessExitAsync(detachedChildPid, TimeSpan.FromSeconds(5)));
            detachedChildPid = 0;
        }
        finally
        {
            if (detachedChildPid > 0)
                _ = kill(detachedChildPid, 9);
            try { File.Delete(projectMarker); } catch (IOException) { }
            try { File.Delete(unixSocketPath); } catch (IOException) { }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string EscapeCString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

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

    [Fact]
    public void Missing_worker_bundle_fails_closed()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var missingBundle = Path.Combine(Path.GetTempPath(), $"matemcp-missing-worker-{Guid.NewGuid():N}.app");
        Assert.Throws<FileNotFoundException>(() => MacOSAppSandboxWorkerSession.Start(missingBundle));
    }
}
