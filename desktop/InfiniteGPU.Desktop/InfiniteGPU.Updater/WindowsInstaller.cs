using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace InfiniteGPU.Updater;

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("73DB1241-1E85-4581-8E4F-A81E1D0F8C57")]
internal partial interface IAttachmentExecute
{
    void SetClientTitle(string title);
    void SetClientGuid(in Guid id);
    void SetLocalPath(string path);
    void SetFileName(string name);
    void SetSource(string source);
    void SetReferrer(string referrer);
    [PreserveSig] int CheckPolicy();
    void Prompt(nint parent, int prompt, out int action);
    [PreserveSig] int Save();
    [PreserveSig] int Execute(nint parent, string? verb, out nint process);
}

/// <summary>Ask Attachment Manager to open the saved, signed release using the normal MSI association.
/// The helper never elevates itself, dismisses a policy prompt or retries a rejected launch.</summary>
internal static partial class WindowsInstaller
{
    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        out IAttachmentExecute attachment);

    [LibraryImport("ole32.dll")]
    private static partial int OleInitialize(nint reserved);

    [LibraryImport("ole32.dll")]
    private static partial void OleUninitialize();

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    private static partial int GetExitCodeProcess(SafeProcessHandle process, out uint exit);

    [LibraryImport("msi.dll", EntryPoint = "MsiQueryProductStateW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int ProductState(string code);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint parent, string text, string title, uint flags);

    internal static void Notify(string text) => MessageBox(0, text, "InfiniteGPU update", 0x40);

    internal static uint? Run(string path, Uri origin)
    {
        Marshal.ThrowExceptionForHR(OleInitialize(0));
        try
        {
            Guid clsid = new("4125DD96-E03A-4103-8F70-E0597D803B9C");
            Guid iid = new("73DB1241-1E85-4581-8E4F-A81E1D0F8C57");
            Marshal.ThrowExceptionForHR(CoCreateInstance(clsid, 0, 1, iid, out var attachment));
            attachment.SetClientTitle("InfiniteGPU");
            attachment.SetLocalPath(path);
            attachment.SetSource(origin.AbsoluteUri);
            nint handle = 0;
            int status = InstallerWindow.Invoke(owner => attachment.Execute(owner, null, out handle));
            using var installer = new SafeProcessHandle(handle, ownsHandle: true);
            if (status != 0) throw new COMException("Windows could not open the verified installer.", status);
            // Shell extensions do not always provide a handle. The installed product must still be checked.
            if (installer.IsInvalid) return null;
            if (WaitForSingleObject(installer, uint.MaxValue) != 0 || GetExitCodeProcess(installer, out uint exit) == 0)
                return null;
            return exit;
        }
        finally { OleUninitialize(); }
    }
}
