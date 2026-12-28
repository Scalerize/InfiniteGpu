using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Desktop.Services;

[SupportedOSPlatform("windows")]
internal static class SandboxLaunch
{
    private const int ShowHandles = 0x100;
    private const int StartSuspended = 4, Unicode = 0x400, Extended = 0x80000, NoWindow = 0x8000000;
    private const int HandleList = 0x20002, SecurityCapabilities = 0x20009;

    internal static (Process Child, SafeFileHandle Job) Start(WorkerProfile profile, WorkerImage image,
        IDictionary<string, string?> variables, long limit, AnonymousPipeServerStream input,
        AnonymousPipeServerStream output, AnonymousPipeServerStream error, bool decoder,
        LocalModuleApproval? approval = null, bool decodeText = false, bool npuCatalog = false)
    {
        if (decodeText && (!image.IsPipeline || image.IsCapture || approval != null || decoder))
            throw new InvalidOperationException("The tokenizer operation cannot run model code.");
        if (npuCatalog && (approval != null || decoder || decodeText || image.IsPipeline || image.IsCapture ||
            Path.GetFileName(image.Executable) != "InfiniteGPU.Inference.Worker.exe" ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)))
            throw new InvalidOperationException("Only a Windows ML inference worker can query the provider catalog.");
        if (approval != null && !image.IsCapture)
            throw new InvalidOperationException("Only a local capture can receive an approved source.");
        // The allow-list is independent of arbitrary handles another library might mark inheritable.
        var handles = new[] { input.ClientSafePipeHandle.DangerousGetHandle(),
            output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle() };
        var startup = new Startup
        {
            Size = Marshal.SizeOf<Startup>(), Flags = ShowHandles,
            Input = handles[0], Output = handles[1], Error = handles[2]
        };
        nuint bytes = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref bytes);
        if (bytes == 0) throw NativeError("Cannot size the AppContainer process attributes.");
        IntPtr attributes = Marshal.AllocHGlobal(checked((int)bytes));
        IntPtr security = IntPtr.Zero, allowed = IntPtr.Zero, env = IntPtr.Zero;
        bool initialized = false;
        ProcessInfo instance;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref bytes))
                throw NativeError("Cannot initialize the AppContainer process attributes.");
            initialized = true;
            startup.Attributes = attributes;
            int securityBytes = 2 * IntPtr.Size + 8;
            security = SecurityBlock(profile.Sid, securityBytes, npuCatalog);
            allowed = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            Marshal.Copy(handles, 0, allowed, handles.Length);
            if (!UpdateProcThreadAttribute(attributes, 0, SecurityCapabilities, security, (nuint)securityBytes,
                    IntPtr.Zero, IntPtr.Zero) ||
                !UpdateProcThreadAttribute(attributes, 0, HandleList, allowed, (nuint)(handles.Length * IntPtr.Size),
                    IntPtr.Zero, IntPtr.Zero))
                throw NativeError("Cannot restrict the worker token and standard handles.");

            variables["TEMP"] = variables["TMP"] = profile.Temporary;
            // Windows resolves the package profile using this known folder during CreateProcessW.
            variables["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string block = string.Join('\0', variables.Where(x => x.Value != null)
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Key + "=" + x.Value)) + '\0';
            env = Marshal.StringToHGlobalUni(block);
            string arguments = image.IsCapture
                ? " -I -B \"" + Path.Combine(image.DirectoryPath, "desktop.py") + "\"" + approval?.Arguments
                : decodeText ? " --tokenizer" : image.IsPipeline ? decoder ? " --decoder" : " --pipeline" :
                npuCatalog ? " --npu-pipe" : " --pipe";
            var command = new StringBuilder("\"" + image.Executable + "\"" + arguments);
            if (!CreateProcessW(image.Executable, command, IntPtr.Zero, IntPtr.Zero, true,
                    StartSuspended | Unicode | Extended | NoWindow, env,
                    image.IsPipeline || image.IsCapture ? profile.Temporary : image.DirectoryPath, ref startup, out instance))
                throw NativeError("Windows could not create the isolated worker.");
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(env);
            Marshal.FreeHGlobal(allowed);
            Marshal.FreeHGlobal(security);
            Marshal.FreeHGlobal(attributes);
            GC.KeepAlive(input);
            GC.KeepAlive(output);
            GC.KeepAlive(error);
            GC.KeepAlive(profile);
        }

        using var native = new SafeProcessHandle(instance.Process, ownsHandle: true);
        using var thread = new SafeFileHandle(instance.Thread, ownsHandle: true);
        SafeFileHandle? job = null;
        Process? child = null;
        try
        {
            // Validate the actual kernel token and install the kill-on-close job before any
            // worker code executes, including native DLL initialization and runtime startup.
            AppContainerToken.Require(native, profile.Identity, npuCatalog);
            job = WindowsWorkerJob.Attach(native, limit);
            child = Process.GetProcessById(instance.ProcessId);
            _ = child.SafeHandle; // Pin this process object before its PID can be reused.
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            if (ResumeThread(thread) != 1) throw NativeError("Cannot start the verified worker.");
            return (child, job);
        }
        catch
        {
            TerminateProcess(native, 1);
            job?.Dispose();
            WaitForSingleObject(native, 5000);
            child?.Dispose();
            throw;
        }
    }

    // Keep SECURITY_CAPABILITIES, its optional SID_AND_ATTRIBUTES, and the SID alive in
    // one allocation through CreateProcessW. Every other launcher keeps the empty list.
    private static IntPtr SecurityBlock(IntPtr identity, int size, bool npuCatalog)
    {
        int entry = 2 * IntPtr.Size;
        int length = npuCatalog ? AppContainerToken.PackageQuery.BinaryLength : 0;
        var block = new byte[size + (npuCatalog ? entry + length : 0)];
        if (npuCatalog) AppContainerToken.PackageQuery.GetBinaryForm(block, size + entry);
        var buffer = Marshal.AllocHGlobal(block.Length);
        try
        {
            Marshal.Copy(block, 0, buffer, block.Length);
            Marshal.WriteIntPtr(buffer, identity);
            if (npuCatalog)
            {
                Marshal.WriteIntPtr(buffer, IntPtr.Size, buffer + size);
                Marshal.WriteInt32(buffer, 2 * IntPtr.Size, 1);
                Marshal.WriteIntPtr(buffer, size, buffer + size + entry);
                Marshal.WriteInt32(buffer, size + IntPtr.Size, 4); // SE_GROUP_ENABLED
            }
            return buffer;
        }
        catch
        {
            Marshal.FreeHGlobal(buffer);
            throw;
        }
    }

    private static Win32Exception NativeError(string message)
    {
        int error = Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"{message} Win32 error {error}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
        public ushort Window, ReservedSize;
        public IntPtr Reserved2, Input, Output, Error;
        public IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, int flags, ref nuint bytes);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributes, int flags, nuint attribute,
        IntPtr value, nuint bytes, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processSecurity,
        IntPtr threadSecurity, bool inherit, int flags, IntPtr environment, string currentDirectory, ref Startup startup,
        out ProcessInfo result);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
