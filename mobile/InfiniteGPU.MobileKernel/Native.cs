using System.Runtime.InteropServices;

namespace InfiniteGPU.MobileKernel;

/// <summary>Android API 37 NativeService, stable NDK Binder and Bionic. No JNI or private entry points.</summary>
internal static unsafe partial class Native
{
    private const string Android = "libandroid.so";
    private const string Binder = "libbinder_ndk.so";
    private const string C = "libc.so";

    [LibraryImport(C, EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int SetEnvironment(string name, string value, int overwrite);

    [LibraryImport("libdl.so")] internal static partial int dladdr(
        delegate* unmanaged[Cdecl]<nint, void> address, nint* info);

    [LibraryImport(Android)] internal static partial void ANativeService_setOnBindCallback(nint service,
        delegate* unmanaged[Cdecl]<nint, ulong, byte*, byte*, nint> callback);
    [LibraryImport(Android)] internal static partial void ANativeService_setOnUnbindCallback(nint service,
        delegate* unmanaged[Cdecl]<nint, ulong, byte> callback);
    [LibraryImport(Android)] internal static partial void ANativeService_setOnDestroyCallback(nint service,
        delegate* unmanaged[Cdecl]<nint, void> callback);

    [LibraryImport(Binder, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint AIBinder_Class_define(string name, delegate* unmanaged[Cdecl]<nint, nint> create,
        delegate* unmanaged[Cdecl]<nint, void> destroy, delegate* unmanaged[Cdecl]<nint, uint, nint, nint, int> transact);
    [LibraryImport(Binder)] internal static partial nint AIBinder_new(nint cls, nint data);
    [LibraryImport(Binder)] internal static partial int AIBinder_getCallingUid();
    [LibraryImport(Binder)] internal static partial int AIBinder_getCallingPid();
    [LibraryImport(Binder)] internal static partial int AParcel_getDataSize(nint parcel);
    [LibraryImport(Binder)] internal static partial int AParcel_getDataPosition(nint parcel);
    [LibraryImport(Binder)] internal static partial int AParcel_readInt64(nint parcel, out long value);
    [LibraryImport(Binder)] internal static partial int AParcel_writeInt32(nint parcel, int value);
    [LibraryImport(Binder)] internal static partial int AParcel_writeInt64(nint parcel, long value);
    [LibraryImport(Binder)] internal static partial int AParcel_readParcelFileDescriptor(nint parcel, out int fd);
    [LibraryImport(C)] internal static partial int getuid();
    [LibraryImport(C)] internal static partial int getpid();
    [LibraryImport(C)] internal static partial int close(int fd);
    [LibraryImport(C)] internal static partial int fstat(int fd, byte* stat);
    [LibraryImport(C)] internal static partial int fcntl(int fd, int operation);
    [LibraryImport(C)] internal static partial int pipe2(int* ends, int flags);
    [LibraryImport(C, SetLastError = true)] internal static partial int socket(int family, int kind, int protocol);
    [LibraryImport(C)] internal static partial void _exit(int status);
}
