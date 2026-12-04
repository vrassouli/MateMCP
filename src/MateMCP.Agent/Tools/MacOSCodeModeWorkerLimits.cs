using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MateMCP.Agent.Tools;

/// <summary>
/// Applies per-process macOS resource ceilings before the Worker accepts untrusted code.
/// RLIMIT_NPROC is set to zero and verified with a real Process.Start probe so the Worker
/// cannot create child processes that could detach from its process group.
/// </summary>
internal static class MacOSCodeModeWorkerLimits
{
    public const string GcHeapHardLimitHex = "0x20000000"; // 512 MiB managed GC heap

    private const int RLimitCpu = 0;
    private const int RLimitFileSize = 1;
    private const int RLimitCore = 4;
    private const int RLimitProcesses = 7;
    private const int RLimitOpenFiles = 8;

    private const ulong CpuSoftSeconds = 120;
    private const ulong CpuHardSeconds = 125;
    private const ulong MaxFileSizeBytes = 16 * 1024 * 1024;
    private const ulong MaxOpenFiles = 1024;
    private const ulong MaxProcesses = 0;
    private const ulong NoCoreDumps = 0;
    private const int ErrnoOperationNotPermitted = 1;
    private const int ErrnoTryAgain = 35;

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

        ApplyLimit(RLimitProcesses, MaxProcesses, MaxProcesses);
        VerifyChildProcessCreationIsBlocked();
        ApplyLimit(RLimitCpu, CpuSoftSeconds, CpuHardSeconds);
        ApplyLimit(RLimitFileSize, MaxFileSizeBytes, MaxFileSizeBytes);
        ApplyLimit(RLimitOpenFiles, MaxOpenFiles, MaxOpenFiles);
        ApplyLimit(RLimitCore, NoCoreDumps, NoCoreDumps);
    }

    private static void VerifyChildProcessCreationIsBlocked()
    {
        try
        {
            using var child = Process.Start(new ProcessStartInfo("/usr/bin/true")
            {
                UseShellExecute = false
            });

            if (child is null)
                throw new InvalidOperationException("The macOS Worker process-creation probe returned no process.");

            try
            {
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
                child.WaitForExit();
            }
            catch (InvalidOperationException) when (child.HasExited)
            {
                // The probe child exited before it could be terminated.
            }
            catch (Win32Exception) when (child.HasExited)
            {
                // The probe child exited before it could be terminated.
            }

            throw new InvalidOperationException("The macOS Worker can still create child processes despite RLIMIT_NPROC=0.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is ErrnoOperationNotPermitted or ErrnoTryAgain)
        {
            // EPERM means the sandbox itself denied execution; EAGAIN confirms RLIMIT_NPROC.
        }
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
