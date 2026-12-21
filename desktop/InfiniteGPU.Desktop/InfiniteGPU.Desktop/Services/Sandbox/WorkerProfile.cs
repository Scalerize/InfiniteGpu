using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;

namespace InfiniteGPU.Desktop.Services;

[SupportedOSPlatform("windows")]
internal sealed class WorkerProfile : IDisposable
{
    private IntPtr _sid;
    internal string Name { get; }
    internal SecurityIdentifier Identity { get; }
    internal IntPtr Sid => _sid;
    internal string Folder { get; }
    internal string Temporary { get; }

    internal WorkerProfile()
    {
        Name = "InfiniteGPU.Worker." + Guid.NewGuid().ToString("N");
        int status = CreateAppContainerProfile(Name, "InfiniteGPU", "Temporary compute worker",
            IntPtr.Zero, 0, out _sid);
        // Only a successful creation transfers ownership. Never open or delete a pre-existing profile.
        if (status != 0)
            throw new Win32Exception(status, $"Unable to create the worker AppContainer (0x{status:X8}).");
        try
        {
            Identity = new SecurityIdentifier(_sid);
            status = GetAppContainerFolderPath(Identity.Value, out IntPtr path);
            if (status != 0)
                throw new Win32Exception(status, $"Unable to locate the worker profile (0x{status:X8}).");
            try
            {
                Folder = Marshal.PtrToStringUni(path) ?? throw new IOException("Missing profile path.");
                if (!Path.IsPathFullyQualified(Folder) ||
                    (File.GetAttributes(Folder) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unexpected AppContainer profile path.");
            }
            finally { Marshal.FreeCoTaskMem(path); }

            // GetAppContainerFolderPath returns the AC subfolder. Windows redirects the
            // worker's own GetTempPath to AC\Temp when it creates the lowbox process.
            Temporary = Path.Combine(Folder, "Temp");
            if ((Directory.CreateDirectory(Temporary).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unexpected AppContainer temp directory.");
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        IntPtr sid = Interlocked.Exchange(ref _sid, IntPtr.Zero);
        if (sid == IntPtr.Zero) return;
        FreeSid(sid);
        int status = 0;
        // A driver or Windows Defender can hold a file transiently after the process has exited.
        for (int attempt = 0; attempt < 7; attempt++)
        {
            if (attempt > 0) Thread.Sleep(20 << (attempt - 1));
            status = DeleteAppContainerProfile(Name);
            if (status == 0) return;
        }
        throw new Win32Exception(status, $"Unable to remove the temporary AppContainer (0x{status:X8}).");
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string title, string description,
        IntPtr capabilities, uint count, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetAppContainerFolderPath(string sid, out IntPtr path);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern IntPtr FreeSid(IntPtr sid);
}
