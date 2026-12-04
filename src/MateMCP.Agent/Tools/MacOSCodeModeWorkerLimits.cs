using System.Runtime.InteropServices;

namespace MateMCP.Agent.Tools;

/// <summary>
/// Applies per-process macOS resource ceilings before the Worker accepts untrusted code.
/// These limits are inherited by child processes. RLIMIT_NPROC is deliberately not used:
/// Darwin applies it per real user ID, which could affect the Agent and unrelated apps.
/// </summary>
internal static class MacOSCodeModeWorkerLimits
{
    public const string GcHeapHardLimitHex = "0x20000000"; // 512 MiB managed GC heap

    private const int RLimitCpu = 0;
    private const int RLimitFileSize = 1;
    private const int RLimitCore = 4;
    private const int RLimitOpenFiles = 8;

    private const ulong CpuSoftSeconds = 120;
    private const ulong CpuHardSeconds = 125;
    private const ulong MaxFileSizeBytes = 16 * 1024 * 1024;
    private const ulong MaxOpenFiles = 1024;
    private const ulong NoCoreDumps = 0;

    public static void Apply()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("macOS Worker limits are available only on macOS.");

        if (!string.Equals(
                Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit"),
                GcHeapHardLimitHex,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The Worker managed heap limit is not configured.");
        }

        ApplyLimit(RLimitCpu, CpuSoftSeconds, CpuHardSeconds);
        ApplyLimit(RLimitFileSize, MaxFileSizeBytes, MaxFileSizeBytes);
        ApplyLimit(RLimitOpenFiles, MaxOpenFiles, MaxOpenFiles);
        ApplyLimit(RLimitCore, NoCoreDumps, NoCoreDumps);
    }

    private static void ApplyLimit(int resource, ulong requestedSoft, ulong requestedHard)
    {
        if (getrlimit(resource, out var current) != 0)
            throw new InvalidOperationException($"Could not read macOS Worker resource limit {resource}.");

        // Never raise a limit inherited from launchd or the invoking environment.
        var hard = Math.Min(requestedHard, current.Maximum);
        var soft = Math.Min(Math.Min(requestedSoft, current.Current), hard);
        var requested = new ResourceLimit(soft, hard);
        if (setrlimit(resource, in requested) != 0)
            throw new InvalidOperationException($"Could not apply macOS Worker resource limit {resource}.");

        if (getrlimit(resource, out var applied) != 0 ||
            applied.Current > requestedSoft || applied.Maximum > requestedHard ||
            applied.Current > applied.Maximum)
        {
            throw new InvalidOperationException($"macOS Worker resource limit {resource} did not remain within its configured ceiling.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ResourceLimit(ulong current, ulong maximum)
    {
        public readonly ulong Current = current;
        public readonly ulong Maximum = maximum;
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getrlimit", SetLastError = true)]
    private static extern int getrlimit(int resource, out ResourceLimit limit);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setrlimit", SetLastError = true)]
    private static extern int setrlimit(int resource, in ResourceLimit limit);
}
