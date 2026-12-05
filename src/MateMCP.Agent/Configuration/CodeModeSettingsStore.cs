using System.Text.Json;
using System.Text.Json.Nodes;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Configuration;

public enum CodeModeToolSelectionMode
{
    Automatic,
    PreferCodeMode,
    TraditionalMcp
}

public sealed record CodeModeSettings(
    CodeModeToolSelectionMode ToolSelectionMode,
    bool IsolatedWorkerEnabled,
    bool IsolatedWorkerSupported,
    string? IsolationUnavailableReason,
    bool IsolationEnvironmentOverride = false,
    bool RestartRequired = false);

public sealed record CodeModeSettingsUpdate(
    CodeModeToolSelectionMode ToolSelectionMode,
    bool IsolatedWorkerEnabled);

public sealed class CodeModeSettingsStore(string configurationPath)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<CodeModeSettings> GetAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var root = await ReadRootAsync(ct);
            var mate = root["Mate"] as JsonObject;
            var codeMode = mate?["CodeMode"] as JsonObject;
            var selection = Enum.TryParse<CodeModeToolSelectionMode>(codeMode?["ToolSelectionMode"]?.GetValue<string>(), true, out var parsed)
                ? parsed
                : CodeModeToolSelectionMode.Automatic;
            var isolation = codeMode?["IsolatedWorkerEnabled"]?.GetValue<bool>() ?? false;
            var environmentOverride = Environment.GetEnvironmentVariable("MATEMCP_Mate__CodeMode__IsolatedWorkerEnabled");
            var hasEnvironmentOverride = environmentOverride is not null;
            var validEnvironmentOverride = bool.TryParse(environmentOverride, out var overridden);
            if (hasEnvironmentOverride) isolation = validEnvironmentOverride && overridden;
            var support = GetIsolationSupport();
            var unavailableReason = hasEnvironmentOverride && !validEnvironmentOverride
                ? "The Agent isolation environment override is not a valid boolean; isolation is treated as disabled."
                : support.Reason;
            return new CodeModeSettings(selection, isolation, support.Supported, unavailableReason, IsolationEnvironmentOverride: hasEnvironmentOverride);
        }
        finally { _gate.Release(); }
    }

    public async Task<CodeModeSettings> UpdateAsync(CodeModeSettingsUpdate update, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(update.ToolSelectionMode))
            throw new ArgumentOutOfRangeException(nameof(update), "Unknown Code Mode tool-selection mode.");

        await _gate.WaitAsync(ct);
        try
        {
            var support = GetIsolationSupport();
            var environmentOverride = Environment.GetEnvironmentVariable("MATEMCP_Mate__CodeMode__IsolatedWorkerEnabled");
            var hasEnvironmentOverride = environmentOverride is not null;
            var validEnvironmentOverride = bool.TryParse(environmentOverride, out var overridden);
            var effectiveIsolation = hasEnvironmentOverride && validEnvironmentOverride && overridden;
            if (hasEnvironmentOverride && update.IsolatedWorkerEnabled != effectiveIsolation)
                throw new InvalidOperationException("Code Mode isolation is controlled by the Agent environment and cannot be changed from Companion.");
            if (!hasEnvironmentOverride && update.IsolatedWorkerEnabled && !support.Supported)
                throw new PlatformNotSupportedException(support.Reason ?? "OS-isolated Code Mode is not supported on this installation.");

            var overrideReason = hasEnvironmentOverride && !validEnvironmentOverride
                ? "The Agent isolation environment override is not a valid boolean; isolation is treated as disabled."
                : support.Reason;

            var root = await ReadRootAsync(ct);
            var mate = root["Mate"] as JsonObject;
            if (mate is null)
            {
                mate = new JsonObject();
                root["Mate"] = mate;
            }
            var codeMode = mate["CodeMode"] as JsonObject;
            var previousIsolation = codeMode?["IsolatedWorkerEnabled"]?.GetValue<bool>() ?? false;
            if (codeMode is null)
            {
                codeMode = new JsonObject();
                mate["CodeMode"] = codeMode;
            }
            codeMode["ToolSelectionMode"] = update.ToolSelectionMode.ToString();
            if (!hasEnvironmentOverride)
                codeMode["IsolatedWorkerEnabled"] = update.IsolatedWorkerEnabled;

            await WriteRootAtomicallyAsync(root, ct);
            return new CodeModeSettings(update.ToolSelectionMode,
                hasEnvironmentOverride ? effectiveIsolation : update.IsolatedWorkerEnabled,
                support.Supported, overrideReason,
                IsolationEnvironmentOverride: hasEnvironmentOverride,
                RestartRequired: !hasEnvironmentOverride && previousIsolation != update.IsolatedWorkerEnabled);
        }
        finally { _gate.Release(); }
    }

    private async Task<JsonObject> ReadRootAsync(CancellationToken ct)
    {
        if (!File.Exists(configurationPath))
            throw new FileNotFoundException("MateMCP Agent configuration file is missing.", configurationPath);

        await using var stream = new FileStream(configurationPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var root = await JsonNode.ParseAsync(stream, cancellationToken: ct);
        return root as JsonObject ?? throw new InvalidDataException("MateMCP Agent configuration root must be a JSON object.");
    }

    private async Task WriteRootAtomicallyAsync(JsonObject root, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(configurationPath)
            ?? throw new InvalidOperationException("Agent configuration path has no parent directory.");
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(configurationPath)}.{Guid.NewGuid():N}.tmp");
        var originalMode = TryGetUnixMode(configurationPath);
        try
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(root, JsonOptions);
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(json, ct);
                await stream.WriteAsync("\n"u8.ToArray(), ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }

            if (originalMode is { } mode)
            {
                if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                {
                    try { File.SetUnixFileMode(tempPath, mode); }
                    catch (UnauthorizedAccessException) { throw; }
                }
            }
            else
            {
                ConfigurationBootstrap.TryRestrictPermissions(tempPath);
            }
            File.Move(tempPath, configurationPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { }
        }
    }

    private static UnixFileMode? TryGetUnixMode(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;
        try { return File.GetUnixFileMode(path); }
        catch (PlatformNotSupportedException) { return null; }
    }

    private static (bool Supported, string? Reason) GetIsolationSupport()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            return (true, null);

        if (OperatingSystem.IsMacOS())
        {
            if (string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
                return (false, "Isolated Code Mode is unavailable in Elevated macOS Agent mode.");

            var bundle = Path.Combine(AppContext.BaseDirectory, MacOSAppSandboxWorkerSession.WorkerBundleName);
            var executable = Path.Combine(bundle, "Contents", "MacOS", "MateMCP.CodeModeWorker");
            if (!File.Exists(executable))
                return (false, "The packaged macOS Code Mode Worker is missing. Update or reinstall the Agent package.");
            return (true, null);
        }

        return (false, "OS-isolated Code Mode is supported only by packaged Windows and macOS Agent installations.");
    }
}
