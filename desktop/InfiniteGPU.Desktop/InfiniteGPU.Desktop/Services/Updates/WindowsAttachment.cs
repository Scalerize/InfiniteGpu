using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace InfiniteGPU.Desktop.Services.Updates;

internal interface IAttachmentPolicy
{
    Task SaveAsync(string path, Uri origin);
    Task OpenInstallerAsync(string path, Uri origin, nint owner);
}

// Let Windows record the source and apply Attachment Manager, antivirus and execution policy.
// Save and Execute can prompt, reject, quarantine or modify a file. Never retry through a shell.
internal sealed class WindowsAttachment : IAttachmentPolicy
{
    private static readonly Guid Services = new("4125DD96-E03A-4103-8F70-E0597D803B9C");

    [ComImport, Guid("73DB1241-1E85-4581-8E4F-A81E1D0F8C57"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAttachmentExecute
    {
        void SetClientTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetClientGuid(in Guid id);
        void SetLocalPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string fileName);
        void SetSource([MarshalAs(UnmanagedType.LPWStr)] string source);
        void SetReferrer([MarshalAs(UnmanagedType.LPWStr)] string referrer);
        [PreserveSig] int CheckPolicy();
        void Prompt(nint parent, int prompt, out int action);
        [PreserveSig] int Save();
        [PreserveSig] int Execute(nint parent, [MarshalAs(UnmanagedType.LPWStr)] string? verb, out nint process);
    }

    public Task SaveAsync(string path, Uri origin) => ApplyAsync(path, origin, null);

    public Task OpenInstallerAsync(string path, Uri origin, nint owner)
    {
        if (owner == 0 || !path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
            !origin.AbsoluteUri.StartsWith(ReleaseManifest.Feed.AbsoluteUri, StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(path), Path.GetFileName(origin.AbsolutePath), StringComparison.Ordinal))
            throw new InvalidDataException("Invalid package.");
        return ApplyAsync(path, origin, owner);
    }

    private static Task ApplyAsync(string path, Uri origin, nint? owner)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            !Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new InvalidDataException("Invalid attachment.");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                var policy = (IAttachmentExecute)Activator.CreateInstance(Type.GetTypeFromCLSID(Services, true)!)!;
                try
                {
                    policy.SetClientTitle("InfiniteGPU");
                    policy.SetLocalPath(path);
                    // Never write a SAS query or credentials into the Internet Zone metadata.
                    policy.SetSource(origin.GetLeftPart(UriPartial.Path));
                    int status;
                    if (owner.HasValue)
                    {
                        status = policy.Execute(owner.Value, null, out nint process);
                        if (process != 0) new SafeProcessHandle(process, ownsHandle: true).Dispose();
                    }
                    else status = policy.Save();
                    if (status != 0 || !File.Exists(path)) throw new UnauthorizedAccessException("Windows declined the file.");
                }
                finally { Marshal.FinalReleaseComObject(policy); }
                completed.TrySetResult();
            }
            catch (Exception ex) { completed.TrySetException(ex); }
        }) { IsBackground = true, Name = "InfiniteGPU file security" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completed.Task;
    }
}
