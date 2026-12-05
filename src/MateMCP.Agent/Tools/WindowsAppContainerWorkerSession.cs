using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MateMCP.Agent.Tools;

public sealed record CodeModeWorkerJobLimits(
    uint ActiveProcessLimit,
    ulong ProcessMemoryLimitBytes,
    ulong JobMemoryLimitBytes,
    uint CpuRatePercent,
    bool CpuHardCapEnabled);

/// <summary>
/// Starts one worker in a fresh AppContainer with no declared capabilities.
/// The profile and its local storage are removed when the session is disposed.
/// </summary>
[SupportedOSPlatform("windows6.2")]
public sealed class WindowsAppContainerWorkerSession : ICodeModeWorkerSession
{
    private const uint HandleFlagInherit = 1;
    private const uint StartfUseStdHandles = 0x100;
    private const uint CreateSuspended = 0x4;
    private const uint CreateUnicodeEnvironment = 0x400;
    private const uint ExtendedStartupInfoPresent = 0x80000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint AttributeHandleList = 0x00020002;
    private const uint AttributeSecurityCapabilities = 0x00020009;
    private const uint JobExtendedLimits = 9;
    private const uint JobCpuRateControl = 15;
    private const uint JobLimitActiveProcess = 0x8;
    private const uint JobLimitProcessMemory = 0x100;
    private const uint JobLimitJobMemory = 0x200;
    private const uint JobLimitKillOnClose = 0x2000;
    private const uint CpuRateEnable = 0x1;
    private const uint CpuRateHardCap = 0x4;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const int TokenIsAppContainer = 29;
    private const int TokenCapabilities = 30;
    private const uint TokenQuery = 0x8;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private const uint WorkerMemoryLimit = 512 * 1024 * 1024;

    private readonly string _profileName;
    private readonly IntPtr _sidPointer;
    private readonly SafeKernelHandle _process;
    private readonly SafeKernelHandle _job;
    private readonly FileStream _hostToWorker;
    private readonly FileStream _workerToHost;
    private int _disposed;

    private WindowsAppContainerWorkerSession(
        string profileName,
        IntPtr sidPointer,
        SafeKernelHandle process,
        SafeKernelHandle job,
        FileStream hostToWorker,
        FileStream workerToHost)
    {
        _profileName = profileName;
        _sidPointer = sidPointer;
        _process = process;
        _job = job;
        _hostToWorker = hostToWorker;
        _workerToHost = workerToHost;
    }

    public Stream HostToWorker => _hostToWorker;
    public Stream WorkerToHost => _workerToHost;
    public bool IsAppContainerProcess => ReadIsAppContainer(_process);
    public int CapabilityCount => ReadCapabilityCount(_process);
    public CodeModeWorkerJobLimits ReadJobLimits()
    {
        var extended = new JobObjectExtendedLimitInformation();
        if (!Native.QueryInformationJobObject(
                _job,
                JobExtendedLimits,
                ref extended,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>(),
                out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var cpu = new JobObjectCpuRateControlInformation();
        if (!Native.QueryInformationJobObject(
                _job,
                JobCpuRateControl,
                ref cpu,
                (uint)Marshal.SizeOf<JobObjectCpuRateControlInformation>(),
                out _))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return new CodeModeWorkerJobLimits(
            extended.BasicLimitInformation.ActiveProcessLimit,
            extended.ProcessMemoryLimit.ToUInt64(),
            extended.JobMemoryLimit.ToUInt64(),
            cpu.CpuRate / 100,
            (cpu.ControlFlags & CpuRateHardCap) != 0);
    }

    public static WindowsAppContainerWorkerSession Start(string workerAssemblyPath)
        => Start(workerAssemblyPath, ["--codemode-worker"]);

    public static WindowsAppContainerWorkerSession Start(
        string workerAssemblyPath,
        IReadOnlyList<string> workerArguments)
    {
        ArgumentNullException.ThrowIfNull(workerArguments);
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            throw new PlatformNotSupportedException("Windows AppContainer requires Windows 8 or later.");

        ArgumentException.ThrowIfNullOrWhiteSpace(workerAssemblyPath);
        workerAssemblyPath = Path.GetFullPath(workerAssemblyPath);
        if (!File.Exists(workerAssemblyPath))
            throw new FileNotFoundException("Code Mode worker assembly was not found.", workerAssemblyPath);

        var profileName = "MateMCP.CodeMode." + Guid.NewGuid().ToString("N");
        IntPtr sidPointer = IntPtr.Zero;
        var profileCreated = false;
        SafeKernelHandle? process = null;
        SafeKernelHandle? job = null;
        SafeFileHandle? parentInput = null;
        SafeFileHandle? parentOutput = null;
        SafeFileHandle? childError = null;
        FileStream? hostInputStream = null;
        FileStream? hostOutputStream = null;
        IntPtr childInput = IntPtr.Zero;
        IntPtr childOutput = IntPtr.Zero;
        IntPtr primaryThread = IntPtr.Zero;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr securityCapabilitiesMemory = IntPtr.Zero;
        IntPtr inheritedHandlesMemory = IntPtr.Zero;
        IntPtr environmentMemory = IntPtr.Zero;
        var attributesInitialized = false;

        try
        {
            var profileHr = Native.CreateAppContainerProfile(
                profileName,
                "MateMCP Code Mode Worker",
                "One-execution worker with no declared capabilities.",
                IntPtr.Zero,
                0,
                out sidPointer);
            Marshal.ThrowExceptionForHR(profileHr);
            profileCreated = true;

            var appLocalData = GetAppContainerFolderPath(new System.Security.Principal.SecurityIdentifier(sidPointer).Value);
            var workerPayloadDirectory = Path.Combine(appLocalData, "Worker");
            var workerTemp = Path.Combine(appLocalData, "Temp");
            Directory.CreateDirectory(workerPayloadDirectory);
            Directory.CreateDirectory(workerTemp);
            var stagedWorkerAssemblyPath = StageWorkerPayload(workerAssemblyPath, workerPayloadDirectory);

            CreateChildInputPipe(out childInput, out var hostInput);
            parentInput = new SafeFileHandle(hostInput, ownsHandle: true);
            CreateChildOutputPipe(out var hostOutput, out childOutput);
            parentOutput = new SafeFileHandle(hostOutput, ownsHandle: true);
            childError = CreateInheritableNullHandle();
            job = CreateConfiguredJob();

            var appHostPath = Path.ChangeExtension(stagedWorkerAssemblyPath, ".exe");
            string executable;
            string[] arguments;
            if (File.Exists(appHostPath))
            {
                executable = appHostPath;
                arguments = workerArguments.ToArray();
            }
            else
            {
                executable = GetDotnetHostPath();
                arguments = [stagedWorkerAssemblyPath, .. workerArguments];
            }

            var commandLine = new StringBuilder(BuildCommandLine(executable, arguments));
            environmentMemory = Marshal.StringToHGlobalUni(BuildEnvironment(appLocalData, workerTemp));

            nuint attributeBytes = 0;
            if (Native.InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attributeBytes) ||
                Marshal.GetLastWin32Error() != 122 || attributeBytes == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            attributeList = Marshal.AllocHGlobal(checked((int)attributeBytes));
            if (!Native.InitializeProcThreadAttributeList(attributeList, 2, 0, ref attributeBytes))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            attributesInitialized = true;

            var securityCapabilities = new SecurityCapabilities
            {
                AppContainerSid = sidPointer,
                Capabilities = IntPtr.Zero,
                CapabilityCount = 0,
                Reserved = 0
            };
            securityCapabilitiesMemory = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
            Marshal.StructureToPtr(securityCapabilities, securityCapabilitiesMemory, false);
            if (!Native.UpdateProcThreadAttribute(
                    attributeList, 0, new IntPtr(AttributeSecurityCapabilities),
                    securityCapabilitiesMemory, (nuint)Marshal.SizeOf<SecurityCapabilities>(),
                    IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            inheritedHandlesMemory = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(inheritedHandlesMemory, 0, childInput);
            Marshal.WriteIntPtr(inheritedHandlesMemory, IntPtr.Size, childOutput);
            Marshal.WriteIntPtr(inheritedHandlesMemory, IntPtr.Size * 2, childError.DangerousGetHandle());
            if (!Native.UpdateProcThreadAttribute(
                    attributeList, 0, new IntPtr(AttributeHandleList),
                    inheritedHandlesMemory, (nuint)(IntPtr.Size * 3),
                    IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = (uint)Marshal.SizeOf<StartupInfoEx>(),
                    Flags = StartfUseStdHandles,
                    StandardInput = childInput,
                    StandardOutput = childOutput,
                    StandardError = childError.DangerousGetHandle()
                },
                AttributeList = attributeList
            };

            if (!Native.CreateProcess(
                    executable, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow,
                    environmentMemory, workerTemp, ref startup, out var processInfo))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            process = new SafeKernelHandle(processInfo.Process, ownsHandle: true);
            primaryThread = processInfo.Thread;
            CloseNativeHandle(ref childInput);
            CloseNativeHandle(ref childOutput);
            childError.Dispose();
            childError = null;

            if (!Native.AssignProcessToJobObject(job, process))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (Native.ResumeThread(primaryThread) == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            Native.CloseHandle(primaryThread);
            primaryThread = IntPtr.Zero;

            if (!ReadIsAppContainer(process))
                throw new InvalidOperationException("Windows did not create the worker with an AppContainer token.");
            if (ReadCapabilityCount(process) != 0)
                throw new InvalidOperationException("Code Mode worker AppContainer token unexpectedly contains capabilities.");

            hostInputStream = new FileStream(parentInput, FileAccess.Write, 4096, isAsync: false);
            parentInput = null;
            hostOutputStream = new FileStream(parentOutput, FileAccess.Read, 4096, isAsync: false);
            parentOutput = null;

            var session = new WindowsAppContainerWorkerSession(
                profileName, sidPointer, process, job, hostInputStream, hostOutputStream);
            sidPointer = IntPtr.Zero;
            profileCreated = false;
            process = null;
            job = null;
            hostInputStream = null;
            hostOutputStream = null;
            return session;
        }
        catch
        {
            var processExited = process is null || process.IsInvalid;
            if (job is not null && !job.IsInvalid)
                _ = Native.TerminateJobObject(job, 0xC000013A);
            if (process is not null && !process.IsInvalid)
            {
                _ = Native.TerminateProcess(process, 0xC000013A);
                processExited = Native.WaitForSingleObject(process, 5000) == WaitObject0;
            }

            hostInputStream?.Dispose();
            hostOutputStream?.Dispose();
            parentInput?.Dispose();
            parentOutput?.Dispose();
            childError?.Dispose();
            CloseNativeHandle(ref childInput);
            CloseNativeHandle(ref childOutput);

            // Closing the Job Object is the final kill-on-close attempt. Keep the
            // process handle alive until after this close so exit can be confirmed.
            job?.Dispose();
            job = null;
            if (!processExited && process is not null && !process.IsInvalid)
                processExited = Native.WaitForSingleObject(process, 5000) == WaitObject0;

            process?.Dispose();
            CleanupProfile(profileName, sidPointer, profileCreated && processExited);
            throw;
        }
        finally
        {
            if (attributesInitialized)
                Native.DeleteProcThreadAttributeList(attributeList);
            if (attributeList != IntPtr.Zero)
                Marshal.FreeHGlobal(attributeList);
            if (securityCapabilitiesMemory != IntPtr.Zero)
                Marshal.FreeHGlobal(securityCapabilitiesMemory);
            if (inheritedHandlesMemory != IntPtr.Zero)
                Marshal.FreeHGlobal(inheritedHandlesMemory);
            if (environmentMemory != IntPtr.Zero)
                Marshal.FreeHGlobal(environmentMemory);
            if (primaryThread != IntPtr.Zero)
                Native.CloseHandle(primaryThread);
        }
    }



    public async Task KillAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (!Native.TerminateJobObject(_job, 0xC000013A))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        await WaitForExitAsync(TimeSpan.FromSeconds(5));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Exception? failure = null;
        var processExited = false;
        try
        {
            await _hostToWorker.DisposeAsync();
            try
            {
                await WaitForExitAsync(TimeSpan.FromSeconds(5));
                processExited = true;
            }
            catch (TimeoutException)
            {
                if (!Native.TerminateJobObject(_job, 0xC000013A))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                await WaitForExitAsync(TimeSpan.FromSeconds(5));
                processExited = true;
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            try
            {
                await _workerToHost.DisposeAsync();
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }

            // Closing the Job Object is the final kill-on-close guarantee, even when
            // the explicit terminate/wait path above failed.
            _job.Dispose();

            if (!processExited)
            {
                try
                {
                    await WaitForExitAsync(TimeSpan.FromSeconds(5));
                    processExited = true;
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }

            _process.Dispose();
            try
            {
                // Do not remove a profile that may still be in use by a live process.
                // Free the temporary SID allocation either way; a failed process exit
                // leaves the profile for a later explicit cleanup rather than racing it.
                CleanupProfile(_profileName, _sidPointer, processExited);
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }
        }

        if (failure is not null)
            throw new InvalidOperationException("Code Mode worker session cleanup did not complete cleanly.", failure);
    }

    private async Task WaitForExitAsync(TimeSpan timeout)
    {
        var milliseconds = checked((uint)timeout.TotalMilliseconds);
        var result = await Task.Run(() => Native.WaitForSingleObject(_process, milliseconds));
        if (result == WaitTimeout)
            throw new TimeoutException("Code Mode worker did not exit within the shutdown window.");
        if (result != WaitObject0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static bool ReadIsAppContainer(SafeKernelHandle process)
    {
        if (!Native.OpenProcessToken(process, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using (token)
        {
            _ = Native.GetTokenInformation(token, TokenIsAppContainer, IntPtr.Zero, 0, out var requiredBytes);
            var error = Marshal.GetLastWin32Error();
            if (error != 122 || requiredBytes < sizeof(int))
                throw new Win32Exception(error);

            var buffer = Marshal.AllocHGlobal(checked((int)requiredBytes));
            try
            {
                if (!Native.GetTokenInformation(token, TokenIsAppContainer, buffer, requiredBytes, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return Marshal.ReadInt32(buffer) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static int ReadCapabilityCount(SafeKernelHandle process)
    {
        if (!Native.OpenProcessToken(process, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using (token)
        {
            _ = Native.GetTokenInformation(token, TokenCapabilities, IntPtr.Zero, 0, out var requiredBytes);
            var error = Marshal.GetLastWin32Error();
            if (error != 122 || requiredBytes < sizeof(int))
                throw new Win32Exception(error);

            var buffer = Marshal.AllocHGlobal(checked((int)requiredBytes));
            try
            {
                if (!Native.GetTokenInformation(token, TokenCapabilities, buffer, requiredBytes, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var count = Marshal.ReadInt32(buffer);
                if (count < 0 || count > 256)
                    throw new InvalidDataException("AppContainer capability count is outside the expected range.");

                return count;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
    private static string GetAppContainerFolderPath(string appContainerSid)
    {
        var hr = Native.GetAppContainerFolderPath(appContainerSid, out var pathPointer);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var path = Marshal.PtrToStringUni(pathPointer);
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException("Windows returned an empty AppContainer local-data path.");
            return Path.GetFullPath(path);
        }
        finally
        {
            if (pathPointer != IntPtr.Zero)
                Native.CoTaskMemFree(pathPointer);
        }
    }

    private static SafeKernelHandle CreateConfiguredJob()
    {
        var job = new SafeKernelHandle(Native.CreateJobObject(IntPtr.Zero, null), ownsHandle: true);
        if (job.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var extended = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobLimitActiveProcess |
                    JobLimitProcessMemory |
                    JobLimitJobMemory |
                    JobLimitKillOnClose,
                ActiveProcessLimit = 1
            },
            ProcessMemoryLimit = new UIntPtr(WorkerMemoryLimit),
            JobMemoryLimit = new UIntPtr(WorkerMemoryLimit)
        };

        if (!Native.SetInformationJobObject(
                job,
                JobExtendedLimits,
                ref extended,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            job.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var cpu = new JobObjectCpuRateControlInformation
        {
            ControlFlags = CpuRateEnable | CpuRateHardCap,
            CpuRate = 5000
        };

        if (!Native.SetInformationJobObject(
                job,
                JobCpuRateControl,
                ref cpu,
                (uint)Marshal.SizeOf<JobObjectCpuRateControlInformation>()))
        {
            job.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return job;
    }

    private static void CreateChildInputPipe(out IntPtr childRead, out IntPtr hostWrite)
    {
        CreatePipePair(out childRead, out hostWrite);
        if (!Native.SetHandleInformation(hostWrite, HandleFlagInherit, 0))
        {
            CloseNativeHandle(ref childRead);
            CloseNativeHandle(ref hostWrite);
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private static void CreateChildOutputPipe(out IntPtr hostRead, out IntPtr childWrite)
    {
        CreatePipePair(out hostRead, out childWrite);
        if (!Native.SetHandleInformation(hostRead, HandleFlagInherit, 0))
        {
            CloseNativeHandle(ref hostRead);
            CloseNativeHandle(ref childWrite);
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    private static void CreatePipePair(out IntPtr readHandle, out IntPtr writeHandle)
    {
        var attributes = new SecurityAttributes
        {
            Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
            SecurityDescriptor = IntPtr.Zero,
            InheritHandle = 1
        };
        if (!Native.CreatePipe(out readHandle, out writeHandle, ref attributes, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static SafeFileHandle CreateInheritableNullHandle()
    {
        var attributes = new SecurityAttributes
        {
            Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
            SecurityDescriptor = IntPtr.Zero,
            InheritHandle = 1
        };

        var handle = Native.CreateFile(
            "NUL",
            GenericWrite,
            FileShareRead | FileShareWrite,
            ref attributes,
            OpenExisting,
            FileAttributeNormal,
            IntPtr.Zero);

        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
    }

    private static string GetDotnetHostPath()
    {
        var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        var candidate = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", "..", "dotnet.exe"));
        if (File.Exists(candidate))
            return candidate;

        var configuredRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            candidate = Path.Combine(configuredRoot, "dotnet.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException("The .NET host executable could not be located for the Code Mode worker.");
    }

    private static string BuildCommandLine(string applicationPath, IEnumerable<string> arguments)
        => string.Join(" ", new[] { QuoteArgument(applicationPath) }.Concat(arguments.Select(QuoteArgument)));

    private static string QuoteArgument(string value)
    {
        var result = new StringBuilder(value.Length + 2);
        result.Append('"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                result.Append('\\', (backslashes * 2) + 1);
                result.Append('"');
                backslashes = 0;
                continue;
            }

            result.Append('\\', backslashes);
            backslashes = 0;
            result.Append(character);
        }

        result.Append('\\', backslashes * 2);
        result.Append('"');
        return result.ToString();
    }

    private static string BuildEnvironment(string appContainerLocalData, string workerTemp)
    {
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["LOCALAPPDATA"] = appContainerLocalData,
            ["TEMP"] = workerTemp,
            ["TMP"] = workerTemp,
            ["DOTNET_EnableDiagnostics"] = "0",
            ["DOTNET_MULTILEVEL_LOOKUP"] = "0"
        };

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
        if (!string.IsNullOrWhiteSpace(systemRoot))
        {
            values["SystemRoot"] = systemRoot;
            values["WINDIR"] = systemRoot;
        }

        var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (string.IsNullOrWhiteSpace(dotnetRoot))
            dotnetRoot = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", ".."));

        values["DOTNET_ROOT"] = dotnetRoot;
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
            values["DOTNET_ROOT_X64"] = dotnetRoot;

        return string.Concat(values.Select(pair => $"{pair.Key}={pair.Value}\0")) + "\0";
    }


    private static string StageWorkerPayload(string workerAssemblyPath, string destinationRoot)
    {
        var sourceRoot = Path.GetDirectoryName(workerAssemblyPath)
            ?? throw new InvalidOperationException("Worker assembly has no parent directory.");
        destinationRoot = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(destinationRoot);

        var pending = new Stack<string>();
        pending.Push(sourceRoot);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var directory in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    continue;

                var relativeDirectory = Path.GetRelativePath(sourceRoot, directory);
                Directory.CreateDirectory(Path.Combine(destinationRoot, relativeDirectory));
                pending.Push(directory);
            }

            foreach (var file in Directory.EnumerateFiles(current))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
                    !IsWorkerPayloadFile(file))
                    continue;

                var relativeFile = Path.GetRelativePath(sourceRoot, file);
                var stagedFile = Path.Combine(destinationRoot, relativeFile);
                Directory.CreateDirectory(Path.GetDirectoryName(stagedFile)!);
                File.Copy(file, stagedFile, overwrite: false);
            }
        }

        var stagedAssembly = Path.Combine(destinationRoot, Path.GetFileName(workerAssemblyPath));
        if (!File.Exists(stagedAssembly))
            throw new FileNotFoundException(
                "Worker assembly was not staged into its private AppContainer directory.",
                stagedAssembly);

        return stagedAssembly;
    }

    private static bool IsWorkerPayloadFile(string file)
    {
        var name = Path.GetFileName(file);
        if (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return false;

        return name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase);
    }

    private static void CleanupProfile(string profileName, IntPtr sidPointer, bool profileCreated)
    {
        if (sidPointer != IntPtr.Zero)
            Native.FreeSid(sidPointer);

        if (!profileCreated)
            return;

        var hr = Native.DeleteAppContainerProfile(profileName);
        if (hr < 0 && hr != unchecked((int)0x80070002))
            Marshal.ThrowExceptionForHR(hr);
    }
    private static void CloseNativeHandle(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            Native.CloseHandle(handle);
        handle = IntPtr.Zero;
    }



    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectCpuRateControlInformation
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeKernelHandle() : base(true) { }

        public SafeKernelHandle(IntPtr handle, bool ownsHandle) : base(ownsHandle)
            => SetHandle(handle);

        protected override bool ReleaseHandle() => Native.CloseHandle(handle);
    }

    private static class Native
    {
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        internal static extern int CreateAppContainerProfile(
            string appContainerName,
            string displayName,
            string description,
            IntPtr capabilities,
            uint capabilityCount,
            out IntPtr appContainerSid);

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetAppContainerFolderPath(string appContainerSid, out IntPtr path);

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        internal static extern int DeleteAppContainerProfile(string appContainerName);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern IntPtr FreeSid(IntPtr sid);

        [DllImport("ole32.dll")]
        internal static extern void CoTaskMemFree(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CreatePipe(
            out IntPtr readPipe,
            out IntPtr writePipe,
            ref SecurityAttributes attributes,
            uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            ref SecurityAttributes securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool QueryInformationJobObject(
            SafeKernelHandle job,
            uint informationClass,
            ref JobObjectExtendedLimitInformation information,
            uint informationLength,
            out uint returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool QueryInformationJobObject(
            SafeKernelHandle job,
            uint informationClass,
            ref JobObjectCpuRateControlInformation information,
            uint informationLength,
            out uint returnLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetInformationJobObject(
            SafeKernelHandle job,
            uint informationClass,
            ref JobObjectExtendedLimitInformation information,
            uint informationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetInformationJobObject(
            SafeKernelHandle job,
            uint informationClass,
            ref JobObjectCpuRateControlInformation information,
            uint informationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool AssignProcessToJobObject(SafeKernelHandle job, SafeKernelHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool TerminateJobObject(SafeKernelHandle job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool TerminateProcess(SafeKernelHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint ResumeThread(IntPtr thread);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint WaitForSingleObject(SafeKernelHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CloseHandle(IntPtr handle);


        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool InitializeProcThreadAttributeList(
            IntPtr attributeList,
            int attributeCount,
            uint flags,
            ref nuint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool UpdateProcThreadAttribute(
            IntPtr attributeList,
            uint flags,
            IntPtr attribute,
            IntPtr value,
            nuint size,
            IntPtr previousValue,
            IntPtr returnSize);

        [DllImport("kernel32.dll")]
        internal static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool CreateProcess(
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfoEx startupInfo,
            out ProcessInformation processInformation);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool OpenProcessToken(
            SafeKernelHandle process,
            uint desiredAccess,
            out SafeKernelHandle token);

        [DllImport("advapi32.dll", SetLastError = true)]
        internal static extern bool GetTokenInformation(
            SafeKernelHandle token,
            int tokenInformationClass,
            IntPtr tokenInformation,
            uint tokenInformationLength,
            out uint returnLength);
    }
}
