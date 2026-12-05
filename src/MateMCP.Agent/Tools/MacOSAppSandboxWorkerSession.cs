using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MateMCP.Agent.Tools;

/// <summary>
/// Starts the independently App-Sandboxed macOS Code Mode Worker app bundle.
/// The Agent remains unsandboxed and communicates only through redirected standard streams.
/// </summary>
public sealed class MacOSAppSandboxWorkerSession : ICodeModeWorkerSession
{
    public const string WorkerBundleName = "MateMCP.CodeModeWorker.app";
    public const string WorkerBundleIdentifier = "com.matemcp.agent.codemode.worker";
    public const string WorkerExecutableName = "MateMCP.CodeModeWorker";

    private static readonly TimeSpan CodeSignatureTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GracefulExitTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(5);
    private const int SigKill = 9;

    private readonly Process _process;
    private readonly Task _standardErrorDrain;
    private readonly MacOSWorkerPhysicalFootprintMonitor _physicalFootprintMonitor;
    private int _disposed;

    private MacOSAppSandboxWorkerSession(Process process)
    {
        _process = process;
        _standardErrorDrain = DrainStandardErrorAsync(process.StandardError);
        _physicalFootprintMonitor = new MacOSWorkerPhysicalFootprintMonitor(
            process,
            MacOSWorkerPhysicalFootprintMonitor.DefaultMaximumFootprintBytes,
            KillAsync);
    }

    public bool PhysicalFootprintLimitExceeded => _physicalFootprintMonitor.LimitExceeded;
    public bool PhysicalFootprintMonitorFailed => _physicalFootprintMonitor.MonitorFailed;

    public Stream HostToWorker => _process.StandardInput.BaseStream;
    public Stream WorkerToHost => _process.StandardOutput.BaseStream;
    public int ProcessId => _process.Id;

    /// <summary>
    /// Starts a Worker bundle from its installed .app path. Signature, bundle identity,
    /// hardened runtime, and the exact sandbox/JIT entitlement set are checked before launch.
    /// </summary>
    public static MacOSAppSandboxWorkerSession Start(string workerBundlePath)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("The App Sandbox Code Mode worker is available only on macOS.");

        ArgumentException.ThrowIfNullOrWhiteSpace(workerBundlePath);
        workerBundlePath = Path.GetFullPath(workerBundlePath);
        var contentsDirectory = Path.Combine(workerBundlePath, "Contents");
        var executableDirectory = Path.Combine(contentsDirectory, "MacOS");
        var executablePath = Path.Combine(executableDirectory, WorkerExecutableName);
        var infoPlistPath = Path.Combine(contentsDirectory, "Info.plist");

        if (!Directory.Exists(workerBundlePath) || !File.Exists(infoPlistPath) || !File.Exists(executablePath))
            throw new FileNotFoundException("The installed macOS Code Mode Worker app bundle is incomplete.", executablePath);

        if (IsLink(workerBundlePath) || IsLink(executablePath))
            throw new InvalidOperationException("The macOS Code Mode Worker app bundle must not contain a linked bundle root or executable.");

        ValidateCodeSignature(workerBundlePath, executablePath, infoPlistPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = executableDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("--codemode-worker");

        // Do not inherit configuration, credentials, project paths, provider tokens,
        // proxy variables, or other Agent environment state. App Sandbox supplies a
        // container-backed HOME to the Worker process.
        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/bin:/bin";
        startInfo.Environment["LANG"] = "en_US.UTF-8";
        // This caps the managed GC heap. Native allocations and the total process
        // footprint are not covered by this runtime setting; POSIX limits are also
        // applied by the Worker before accepting an execution request.
        startInfo.Environment["DOTNET_GCHeapHardLimit"] = MacOSCodeModeWorkerLimits.GcHeapHardLimitHex;
        startInfo.Environment["DOTNET_GCConserveMemory"] = "9";

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The macOS Code Mode Worker process could not be started.");

            EnsureDedicatedProcessGroup(process);
            return new MacOSAppSandboxWorkerSession(process);
        }
        catch
        {
            try
            {
                if (process.Id > 0 && !process.HasExited)
                {
                    _ = kill(-process.Id, SigKill);
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit((int)KillTimeout.TotalMilliseconds);
                }
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            catch (SystemException) { }
            finally { process.Dispose(); }
            throw;
        }
    }

    public async Task KillAsync()
    {
        if (!_process.HasExited)
        {
            // Kill ordinary descendants as a group first, then sweep descendants that
            // changed groups but remain parented to the Worker. RLIMIT_NPROC=0 prevents
            // new Worker children after startup; this cleanup is defense-in-depth.
            // Avoid signaling a stale process-group ID after the leader has exited.
            _ = kill(-_process.Id, SigKill);
            try { _process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (_process.HasExited) { }
            catch (Win32Exception) when (_process.HasExited) { }
        }

        using var timeout = new CancellationTokenSource(KillTimeout);
        await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
    }

    private static void EnsureDedicatedProcessGroup(Process process)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 2);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (process.HasExited)
                throw new InvalidOperationException("The macOS Code Mode Worker exited before establishing its private process group.");
            if (getpgid(process.Id) == process.Id)
                return;
            Thread.Sleep(10);
        }
        throw new TimeoutException("The macOS Code Mode Worker did not establish its private process group.");
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int getpgid(int processId);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "kill", SetLastError = true)]
    private static extern int kill(int processId, int signal);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            try { _process.StandardInput.Close(); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }

            if (!_process.HasExited)
            {
                using var timeout = new CancellationTokenSource(GracefulExitTimeout);
                try
                {
                    await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    await KillAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { await _physicalFootprintMonitor.DisposeAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
            try { _process.StandardOutput.Close(); } catch (IOException) { }
            try { _process.StandardError.Close(); } catch (IOException) { }
            try { await _standardErrorDrain.ConfigureAwait(false); } catch (IOException) { }
            _process.Dispose();
        }
    }

    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    private static void ValidateCodeSignature(string bundlePath, string executablePath, string infoPlistPath)
    {
        _ = RunCodeSign("--verify", "--deep", "--strict", bundlePath);

        var info = XDocument.Load(infoPlistPath);
        var bundleIdentifier = info.Root?.Element("dict")?.Elements()
            .Chunk(2)
            .FirstOrDefault(pair => pair.Length == 2 && pair[0].Name == "key" && pair[0].Value == "CFBundleIdentifier")?[1].Value;
        if (!string.Equals(bundleIdentifier, WorkerBundleIdentifier, StringComparison.Ordinal))
            throw new InvalidOperationException("The macOS Code Mode Worker app bundle has an unexpected bundle identifier.");

        // Read the main Mach-O executable rather than the generic .app wrapper.
        // codesign attaches entitlements to the executable's code signature.
        var display = RunCodeSign("-dv", "--verbose=4", executablePath);
        var identifier = display.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith("Identifier=", StringComparison.Ordinal))?["Identifier=".Length..].Trim();
        if (!string.Equals(identifier, WorkerBundleIdentifier, StringComparison.Ordinal))
            throw new InvalidOperationException("The macOS Code Mode Worker has an unexpected code-signing identifier.");

        var flagsLine = display.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith("CodeDirectory ", StringComparison.Ordinal));
        if (flagsLine is null || !Regex.IsMatch(flagsLine, @"\bruntime\b", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The macOS Code Mode Worker must be signed with the Hardened Runtime.");

        var entitlementOutput = RunCodeSign("-d", "--entitlements", ":-", executablePath);
        var xmlStart = entitlementOutput.IndexOf("<?xml", StringComparison.Ordinal);
        var xmlEnd = entitlementOutput.IndexOf("</plist>", xmlStart, StringComparison.Ordinal);
        if (xmlStart < 0 || xmlEnd < 0)
            throw new InvalidOperationException("The macOS Code Mode Worker signature does not contain readable entitlements.");

        var entitlementXml = entitlementOutput[xmlStart..(xmlEnd + "</plist>".Length)];
        XDocument document;
        using (var stringReader = new StringReader(entitlementXml))
        using (var xmlReader = XmlReader.Create(stringReader, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null
        }))
        {
            document = XDocument.Load(xmlReader);
        }

        var values = ReadEntitlements(document);
        if (values.Count != 2 ||
            !values.TryGetValue("com.apple.security.app-sandbox", out var sandboxEnabled) || !sandboxEnabled ||
            !values.TryGetValue("com.apple.security.cs.allow-jit", out var jitEnabled) || !jitEnabled)
        {
            throw new InvalidOperationException(
                "The macOS Code Mode Worker must have only App Sandbox and Hardened Runtime JIT entitlements.");
        }
    }

    private static Dictionary<string, bool> ReadEntitlements(XDocument document)
    {
        var dictionary = document.Root?.Element("dict")
            ?? throw new InvalidDataException("The Worker code-signing entitlements are not a plist dictionary.");
        var nodes = dictionary.Elements().ToArray();
        if (nodes.Length % 2 != 0)
            throw new InvalidDataException("The Worker code-signing entitlements plist is malformed.");

        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var index = 0; index < nodes.Length; index += 2)
        {
            if (nodes[index].Name != "key")
                throw new InvalidDataException("The Worker code-signing entitlements plist contains an invalid key.");
            var key = nodes[index].Value;
            var enabled = nodes[index + 1].Name == "true";
            if (!enabled && nodes[index + 1].Name != "false")
                throw new InvalidDataException("The Worker code-signing entitlements plist contains a non-boolean value.");
            if (!result.TryAdd(key, enabled))
                throw new InvalidDataException("The Worker code-signing entitlements plist contains duplicate keys.");
        }
        return result;
    }

    private static string RunCodeSign(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/codesign",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The macOS code-signature verifier could not be started.");
        if (!process.WaitForExit((int)CodeSignatureTimeout.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("macOS code-signature verification timed out.");
        }

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("The macOS Code Mode Worker code signature is invalid.");
        return output + Environment.NewLine + error;
    }

    private static async Task DrainStandardErrorAsync(StreamReader reader)
    {
        var buffer = new char[2048];
        try
        {
            while (await reader.ReadAsync(buffer).ConfigureAwait(false) > 0) { }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
