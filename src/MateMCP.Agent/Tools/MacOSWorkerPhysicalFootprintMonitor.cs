using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MateMCP.Agent.Tools;

/// <summary>
/// Best-effort parent-side watchdog for a macOS Worker physical-memory footprint.
/// Darwin does not expose a supported per-process hard resident-footprint rlimit, so
/// this samples the kernel-reported footprint and terminates the Worker when exceeded.
/// </summary>
internal sealed class MacOSWorkerPhysicalFootprintMonitor : IAsyncDisposable
{
    public const ulong DefaultMaximumFootprintBytes = 3UL * 1024 * 1024 * 1024;
    private const int RUsageInfoV4 = 4;
    private const int RUsageInfoV4Size = 296;
    private const int PhysicalFootprintOffset = 72;
    private static readonly TimeSpan SamplingInterval = TimeSpan.FromMilliseconds(10);

    private readonly Process _process;
    private readonly Func<Task> _terminateAsync;
    private readonly ulong _maximumFootprintBytes;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _monitorTask;
    private int _limitExceeded;
    private int _monitorFailed;
    private int _sampleCount;
    private long _peakObservedFootprintBytes;
    private int _disposed;

    public bool LimitExceeded => Volatile.Read(ref _limitExceeded) != 0;
    public bool MonitorFailed => Volatile.Read(ref _monitorFailed) != 0;
    public ulong MaximumFootprintBytes => _maximumFootprintBytes;
    public ulong PeakObservedFootprintBytes => checked((ulong)Math.Max(0, Interlocked.Read(ref _peakObservedFootprintBytes)));
    public int SampleCount => Volatile.Read(ref _sampleCount);

    public MacOSWorkerPhysicalFootprintMonitor(Process process, ulong maximumFootprintBytes, Func<Task> terminateAsync)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(terminateAsync);
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("macOS physical-footprint monitoring is available only on macOS.");
        if (maximumFootprintBytes == 0)
            throw new ArgumentOutOfRangeException(nameof(maximumFootprintBytes));

        _process = process;
        _maximumFootprintBytes = maximumFootprintBytes;
        _terminateAsync = terminateAsync;
        var initialFootprint = ReadPhysicalFootprintBytes(process.Id);
        _peakObservedFootprintBytes = checked((long)initialFootprint);
        _monitorTask = Task.Run(MonitorAsync);
    }

    public static ulong ReadPhysicalFootprintBytes(int processId)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("macOS physical-footprint monitoring is available only on macOS.");
        if (processId <= 0)
            throw new ArgumentOutOfRangeException(nameof(processId));

        var buffer = Marshal.AllocHGlobal(RUsageInfoV4Size);
        try
        {
            if (proc_pid_rusage(processId, RUsageInfoV4, buffer) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new Win32Exception(error, $"Could not read physical memory footprint for Worker process {processId}.");
            }

            var footprint = Marshal.ReadInt64(buffer, PhysicalFootprintOffset);
            if (footprint < 0)
                throw new InvalidDataException("macOS returned a negative Worker physical-memory footprint.");
            return (ulong)footprint;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private async Task MonitorAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(SamplingInterval, _stop.Token).ConfigureAwait(false);
                if (_process.HasExited)
                    return;

                ulong footprint;
                try { footprint = ReadPhysicalFootprintBytes(_process.Id); }
                catch (Win32Exception) when (_process.HasExited) { return; }

                RecordFootprintSample(footprint);
                if (footprint <= _maximumFootprintBytes)
                    continue;

                Interlocked.Exchange(ref _limitExceeded, 1);
                await _terminateAsync().ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Normal session shutdown.
        }
        catch
        {
            Interlocked.Exchange(ref _monitorFailed, 1);
            try { await _terminateAsync().ConfigureAwait(false); }
            catch { /* The monitor failure is already recorded. */ }
        }
    }

    private void RecordFootprintSample(ulong footprint)
    {
        Interlocked.Increment(ref _sampleCount);
        var observed = checked((long)footprint);
        var peak = Interlocked.Read(ref _peakObservedFootprintBytes);
        while (observed > peak)
        {
            var prior = Interlocked.CompareExchange(ref _peakObservedFootprintBytes, observed, peak);
            if (prior == peak)
                return;
            peak = prior;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop.Cancel();
        try { await _monitorTask.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "proc_pid_rusage", SetLastError = true)]
    private static extern int proc_pid_rusage(int processId, int flavor, IntPtr buffer);
}
