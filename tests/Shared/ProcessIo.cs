using System.Runtime.InteropServices;

namespace InfiniteGPU.Testing;

// Process-wide logical I/O, including pipes and cached reads. Not physical disk traffic.
[StructLayout(LayoutKind.Sequential)]
internal readonly struct ProcessIo
{
    private readonly ulong reads, writes, other, readBytes, writtenBytes, otherBytes;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(nint process, out ProcessIo counters);

    internal static ProcessIo? Capture()
    {
        if (!OperatingSystem.IsWindows()) return null;
        // GetCurrentProcess() pseudo-handle, valid only within this process.
        return GetProcessIoCounters(-1, out var counters) ? counters : null;
    }

    internal sealed record Counts(ulong ReadOperations, ulong WriteOperations, ulong OtherOperations,
        ulong ReadBytes, ulong WrittenBytes, ulong OtherBytes);

    internal static Counts? Since(ProcessIo? before)
    {
        if (before is not { } start || Capture() is not { } end) return null;
        return new(checked(end.reads - start.reads), checked(end.writes - start.writes),
            checked(end.other - start.other), checked(end.readBytes - start.readBytes),
            checked(end.writtenBytes - start.writtenBytes), checked(end.otherBytes - start.otherBytes));
    }
}
