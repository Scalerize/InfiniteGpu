using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using static InfiniteGPU.MobileKernel.Native;

namespace InfiniteGPU.MobileKernel;

internal static unsafe class Isolation
{
    private const int CloseOnExec = 0x80000;
    private const int NonBlocking = 0x800;
    private const int FGetFl = 3;
    private const int ModeMask = 0xf000;
    private const int Fifo = 0x1000;
    private static readonly Lazy<ulong> PipeDevice = new(GetPipeDevice);

    internal static bool NetworkDenied()
    {
        // Check the effective UID on this exact process without binding or sending a packet.
        foreach (int family in new[] { 2, 10 }) // AF_INET, AF_INET6
        foreach (int type in new[] { 1, 2 }) // SOCK_STREAM, SOCK_DGRAM
        {
            int fd = socket(family, type | CloseOnExec, type == 1 ? 6 : 17);
            int error = Marshal.GetLastPInvokeError();
            if (fd >= 0) { close(fd); return false; }
            if (error is not (1 or 13) && !(family == 10 && error == 97)) return false;
        }
        return true;
    }

    internal static FileStream Receive(nint parcel, FileAccess access, out ulong inode)
    {
        if (AParcel_readParcelFileDescriptor(parcel, out int fd) != 0 || fd < 0) throw new InvalidDataException();
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (Inspect(fd, access, out inode) != PipeDevice.Value) throw new InvalidDataException();
            return new FileStream(handle, access, 32768, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    private static ulong GetPipeDevice()
    {
        int* ends = stackalloc int[2];
        if (pipe2(ends, CloseOnExec) != 0) throw new IOException();
        try { return Inspect(ends[0], FileAccess.Read, out _); }
        finally { close(ends[0]); close(ends[1]); }
    }

    private static ulong Inspect(int fd, FileAccess access, out ulong inode)
    {
        // Bionic sys/stat.h, __STAT64_BODY. Only the two supported LP64 layouts are accepted.
        int offset = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => 16, Architecture.X64 => 24, _ => throw new PlatformNotSupportedException()
        };
        byte* stat = stackalloc byte[144];
        int required = access switch { FileAccess.Read => 0, FileAccess.Write => 1, _ => throw new InvalidDataException() };
        if (fstat(fd, stat) != 0 || (*(uint*)(stat + offset) & ModeMask) != Fifo ||
            (fcntl(fd, FGetFl) & (3 | NonBlocking)) != required) throw new InvalidDataException();
        inode = *(ulong*)(stat + 8);
        return *(ulong*)stat;
    }
}
