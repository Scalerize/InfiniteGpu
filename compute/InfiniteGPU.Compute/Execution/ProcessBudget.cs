using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Compute.Execution;

/// <summary>Apply a process-wide commit ceiling, including native allocations, to a standalone Windows worker.</summary>
public static class ProcessBudget
{
    /// <summary>
    /// A discrete adapter can still need host staging. On unified memory the driver may
    /// charge both the uploaded copy and an equally large transfer to the Windows Job.
    /// The original CPU tensor stays live so that each operation can fall back locally.
    /// </summary>
    public static long ProjectionBytes(long processLimit, long stageBytes, long adapterLimit)
    {
        const long driverMargin = 24L << 20;
        if (stageBytes < 0 || processLimit <= stageBytes || adapterLimit <= 0) return 0;
        long afterDriver = processLimit - stageBytes - driverMargin;
        return afterDriver <= 0 ? 0 : Math.Min(adapterLimit, afterDriver / 2);
    }

    private const int ExtendedLimitInformation = 9;
    private const uint LimitProcessMemory = 0x100;
    private const uint HardWorkingSetMaximum = 4;
    private const uint SoftWorkingSetMinimum = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint Processes;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Extended
    {
        public Limits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, nint name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref Extended information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(nint process, nuint minimum, nuint maximum, uint flags);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    public static IDisposable LimitWindowsWorker(long bytes)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("A 64-bit Windows worker is required.");
        if (bytes < 128L * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(bytes));
        var job = CreateJobObject(0, 0);
        try
        {
            var limit = new Extended { Basic = new Limits { Flags = LimitProcessMemory }, ProcessMemory = checked((nuint)bytes) };
            var process = GetCurrentProcess();
            if (job.IsInvalid || !SetInformationJobObject(job, ExtendedLimitInformation, ref limit, (uint)Marshal.SizeOf<Extended>())
                || !AssignProcessToJobObject(job, process) ||
                !SetProcessWorkingSetSizeEx(process, 2 * 1024 * 1024, limit.ProcessMemory,
                    HardWorkingSetMaximum | SoftWorkingSetMinimum))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }
}
