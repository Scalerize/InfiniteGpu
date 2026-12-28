using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Desktop.Services;

/// <summary>
/// A private Windows job per native runtime. No task bytes are passed before assignment.
/// This limits process count and committed memory, not GPU memory or user-token access.
/// </summary>
internal static class WindowsWorkerJob
{
    internal const long MiB = 1L << 20;
    private const uint ActiveProcess = 0x8, ProcessMemory = 0x100, DieOnFault = 0x400, KillOnClose = 0x2000;
    private const uint Flags = ActiveProcess | ProcessMemory | DieOnFault | KillOnClose;
    private const int ExtendedLimitInformation = 9;

    internal static long HostCeiling()
    {
        long physical = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (physical <= 0) throw new InsufficientMemoryException("Cannot determine the worker's physical memory.");
        return Environment.Is64BitProcess ? physical / 2 : Math.Min(1536 * MiB, physical / 2);
    }

    // Standalone cluster participants own their job. They do not inherit the
    // isolated-worker handshake or kill-on-close policy of a child process.
    internal static SafeFileHandle LimitCurrentProcess(long bytes)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("A 64-bit Windows worker is required.");
        if (bytes < 128 * MiB) throw new ArgumentOutOfRangeException(nameof(bytes));
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        return Apply(current.SafeHandle, bytes, standalone: true);
    }

    internal static SafeFileHandle Attach(SafeProcessHandle child, long limit) =>
        Apply(child, limit, standalone: false);

    private static SafeFileHandle Apply(SafeProcessHandle process, long limit, bool standalone)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        var job = CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            var info = new Extended
            {
                Basic = standalone ? new Basic { Limits = ProcessMemory } :
                    new Basic { Limits = Flags, MaxProcesses = 1 },
                Memory = checked((nuint)limit)
            };
            if (job.IsInvalid || !SetInformationJobObject(job, ExtendedLimitInformation, ref info, Marshal.SizeOf<Extended>()) ||
                !AssignProcessToJobObject(job, process))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not enforce worker process limits.");
            const uint softMinimum = 2, hardMaximum = 4;
            if (standalone && !SetProcessWorkingSetSizeEx(process, 2 * 1024 * 1024, info.Memory, softMinimum | hardMaximum))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not enforce the worker working set.");
            return job;
        }
        catch { job.Dispose(); throw; }
    }

    internal static long PeakCommit(SafeFileHandle job)
    {
        if (job.IsClosed || job.IsInvalid) return 0;
        return QueryInformationJobObject(job.DangerousGetHandle(), ExtendedLimitInformation,
            out var info, Marshal.SizeOf<Extended>(), IntPtr.Zero) ? checked((long)info.PeakMemory) : 0;
    }

    // Only called by the worker after receiving the handshake from the parent.
    internal static long ReadCurrentLimit()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (!QueryInformationJobObject(IntPtr.Zero, ExtendedLimitInformation, out var info, Marshal.SizeOf<Extended>(), IntPtr.Zero) ||
            (info.Basic.Limits & Flags) != Flags || info.Basic.MaxProcesses != 1 || info.Memory == 0)
            throw new InvalidOperationException("The worker must be launched inside its bounded job.");
        return checked((long)info.Memory);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Basic
    {
        public long ProcessTime, JobTime;
        public uint Limits;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint MaxProcesses;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Extended
    {
        public Basic Basic;
        public ulong ReadCalls, WriteCalls, OtherCalls, ReadBytes, WriteBytes, OtherBytes;
        public nuint Memory, JobMemory, PeakMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr security, string? name);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref Extended data, int length);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(SafeProcessHandle process, nuint minimum, nuint maximum, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int type, out Extended data, int length, IntPtr written);
}
