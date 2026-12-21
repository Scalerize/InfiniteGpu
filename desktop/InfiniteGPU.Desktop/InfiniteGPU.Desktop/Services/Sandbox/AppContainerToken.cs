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

    internal static void RequireCurrent()
    {
        using var current = Process.GetCurrentProcess();
        Require(current.SafeHandle, null);
    }

    internal static void Require(SafeProcessHandle process, SecurityIdentifier? expected)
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
                Read(TokenCapabilities);
                if (Marshal.ReadInt32(buffer) != 0)
                    throw new InvalidOperationException("The ONNX worker must not have additional capabilities.");
                Read(TokenAppContainerSid);
                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == IntPtr.Zero || expected != null && !new SecurityIdentifier(sid).Equals(expected))
                    throw new InvalidOperationException("Unexpected AppContainer identity.");
            }
            finally { Marshal.FreeHGlobal(buffer); }

            void Read(int field)
            {
                if (!GetTokenInformation(token, field, buffer, BufferSize, out int bytes) || bytes < 4)
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "Unable to verify the AppContainer token.");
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
