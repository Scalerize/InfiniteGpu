using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Validate the process token in both the trusted launcher and the worker before any model input.</summary>
[SupportedOSPlatform("windows")]
internal static class AppContainerToken
{
    private const int TokenIsAppContainer = 29, TokenCapabilities = 30, TokenAppContainerSid = 31;
    private const int TokenQuery = 8;
    private const int BufferSize = 4096;

    // Windows App SDK ML 1.8.2109, "Unpackaged AppContainer Processes".
    // This is the Windows packageQuery capability, never a SID supplied by a caller.
    internal static SecurityIdentifier PackageQuery { get; } =
        new("S-1-15-3-1024-1962849891-688487262-3571417821-3628679630-802580238-1922556387-206211640-3335523193");

    internal static void RequireCurrent(bool npuCatalog = false)
    {
        using var current = Process.GetCurrentProcess();
        Require(current.SafeHandle, null, npuCatalog);
    }

    internal static void Require(SafeProcessHandle process, SecurityIdentifier? expected, bool npuCatalog = false)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "The worker access token could not be opened.");
        using (token)
        {
            var buffer = Marshal.AllocHGlobal(BufferSize);
            try
            {
                Read(TokenIsAppContainer);
                if (Marshal.ReadInt32(buffer) != 1)
                    throw new InvalidOperationException("The worker is not running inside a Windows AppContainer.");
                int length = Read(TokenCapabilities);
                int count = Marshal.ReadInt32(buffer);
                if (count != (npuCatalog ? 1 : 0))
                    throw new InvalidOperationException("Unexpected worker capabilities.");
                if (npuCatalog)
                {
                    // TOKEN_GROUPS aligns the first SID_AND_ATTRIBUTES to the pointer width.
                    int pointer = IntPtr.Size;
                    if (length < 2 * pointer + sizeof(int)) throw new InvalidOperationException("Invalid capability list.");
                    var entry = Marshal.ReadIntPtr(buffer, pointer);
                    int flags = Marshal.ReadInt32(buffer, 2 * pointer);
                    const int enabled = 4, validFlags = 1 | 2 | enabled;
                    if (entry == IntPtr.Zero || (flags & enabled) == 0 || (flags & ~validFlags) != 0 ||
                        !PackageQuery.Equals(new SecurityIdentifier(entry)))
                        throw new InvalidOperationException("The NPU worker requires exactly packageQuery.");
                }
                Read(TokenAppContainerSid);
                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero || expected != null && !new SecurityIdentifier(sid).Equals(expected))
                    throw new InvalidOperationException("Unexpected AppContainer identity.");
            }
            finally { Marshal.FreeHGlobal(buffer); }

            int Read(int field)
            {
                if (!GetTokenInformation(token, field, buffer, BufferSize, out int bytes) || bytes < 4)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Unable to verify the AppContainer token.");
                return bytes;
            }
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int field,
        IntPtr data, int length, out int written);
}
