#if MOBILE_ONLINE
using Android.OS;
using Android.Systems;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Consuming a descriptor transfers ownership to a FileStream exactly once.</summary>
internal sealed class KernelPipe : IDisposable
{
    // Both named FIFOs and anonymous pipes report S_IFIFO. Android's anonymous
    // pipes live on the kernel's pipefs, distinct from any app-writable filesystem.
    // Obtain its device number locally without consulting a path supplied by a caller.
    private static readonly Lazy<long> AnonymousDevice = new(() =>
    {
        using var sample = new KernelPipe();
        using var stat = Os.Fstat(sample._ends[0].FileDescriptor!) ?? throw new IOException();
        return stat.StDev;
    });

    private readonly ParcelFileDescriptor[] _ends = ParcelFileDescriptor.CreatePipe() ?? throw new IOException();
    private bool _sentRead, _sentWrite;

    internal void SendReader(Parcel data, bool native = false)
    {
        Send(data, _ends[0], native);
        _ends[0].Close();
        _sentRead = true;
    }

    internal void SendWriter(Parcel data, bool native = false)
    {
        Send(data, _ends[1], native);
        _ends[1].Close();
        _sentWrite = true;
    }

    private static void Send(Parcel data, ParcelFileDescriptor descriptor, bool native)
    {
        if (!native) data.WriteFileDescriptor(descriptor.FileDescriptor!);
        else
        {
            // AParcel_readParcelFileDescriptor expects a nullable Parcelable, not a raw descriptor.
            data.WriteInt(1);
            descriptor.WriteToParcel(data, 0);
        }
    }

    internal FileStream OpenWrite()
    {
        _sentWrite = true;
        return Take(_ends[1], FileAccess.Write);
    }

    internal FileStream OpenRead()
    {
        _sentRead = true;
        return Take(_ends[0], FileAccess.Read);
    }

    internal static FileStream Receive(Parcel data, FileAccess access, out long inode)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30)) throw new PlatformNotSupportedException();
        using var descriptor = data.ReadFileDescriptor() ?? throw new InvalidDataException();
        try
        {
            var fd = descriptor.FileDescriptor ?? throw new InvalidDataException();
            using var stat = Os.Fstat(fd);
            if (stat == null || (stat.StMode & OsConstants.SIfmt) != OsConstants.SIfifo ||
                stat.StDev != AnonymousDevice.Value)
                throw new InvalidDataException();
            var flags = Os.FcntlInt(fd, OsConstants.FGetfl, 0);
            if ((flags & OsConstants.ONonblock) != 0) throw new InvalidDataException();
            var mode = flags & OsConstants.OAccmode;
            if (access switch
            {
                FileAccess.Read => mode != OsConstants.ORdonly,
                FileAccess.Write => mode != OsConstants.OWronly,
                _ => true
            }) throw new InvalidDataException();
            inode = stat.StIno;
        }
        catch { descriptor.Close(); throw; }
        return Take(descriptor, access);
    }

    private static FileStream Take(ParcelFileDescriptor descriptor, FileAccess access)
    {
        var handle = new SafeFileHandle(descriptor.DetachFd(), ownsHandle: true);
        try { return new FileStream(handle, access, 32768, isAsync: false); }
        catch { handle.Dispose(); throw; }
    }

    public void Dispose()
    {
        try
        {
            if (!_sentRead) _ends[0].Close();
            if (!_sentWrite) _ends[1].Close();
        }
        finally
        {
            _ends[0].Dispose();
            _ends[1].Dispose();
        }
    }
}
#endif
