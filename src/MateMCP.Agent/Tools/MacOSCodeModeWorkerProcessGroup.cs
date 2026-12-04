using System.Runtime.InteropServices;

namespace MateMCP.Agent.Tools;

/// <summary>
/// Gives the macOS Worker a dedicated process group before it accepts untrusted code.
/// Group termination cleans up ordinary descendants; App Sandbox does not prevent a
/// non-leader child from calling setsid(), so detached/reparented descendants can escape.
/// The host also performs a best-effort process-tree sweep.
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
