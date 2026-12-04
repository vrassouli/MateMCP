using System.Runtime.InteropServices;

namespace MateMCP.Agent.Tools;

/// <summary>
/// Gives the macOS Worker a dedicated process group before it accepts untrusted code.
/// App Sandbox denies setsid() in the local probe; the host also sweeps the process tree.
/// </summary>
internal static class MacOSCodeModeWorkerProcessGroup
{
    public static void JoinOwnProcessGroup()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("macOS Worker process groups are available only on macOS.");
        if (setpgid(0, 0) != 0)
            throw new InvalidOperationException("The macOS Code Mode Worker could not establish its private process group.");
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setpgid", SetLastError = true)]
    private static extern int setpgid(int processId, int processGroupId);
}
