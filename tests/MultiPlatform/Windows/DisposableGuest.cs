using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using InfiniteGPU.Desktop.Services.Updates;
using Microsoft.Win32;

namespace InfiniteGPU.RollbackCheck;

internal static class DisposableGuest
{
    internal static string InstalledRoot => Path.GetDirectoryName(UpdateHandoff.DesktopPath)!;

    internal static void Require()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ||
            RuntimeInformation.OSArchitecture != Architecture.X64 ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !Environment.UserInteractive || NetworkInterface.GetIsNetworkAvailable())
            throw new InvalidOperationException("Expected an offline interactive Windows 11 x64 guest.");

        using var id = WindowsIdentity.GetCurrent();
        if (id.IsSystem || !new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Use the elevated desktop account inside the guest.");

        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        if ((bios?.GetValue("SystemManufacturer"), bios?.GetValue("SystemProductName")) is not
            (("Microsoft Corporation", "Virtual Machine") or ("VMware, Inc.", "VMware Virtual Platform") or
             ("innotek GmbH" or "Oracle Corporation", "VirtualBox")))
            throw new InvalidOperationException("No supported virtual guest was identified.");

        // A copied executable or command alone is insufficient. The operator
        // explicitly marks this offline checkpoint for the destructive test.
        using var identity = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        string data = DirectoryOnGuest(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        string marker = Path.Combine(data, "InfiniteGPU-G5.disposable");
        if (!Guid.TryParse(identity?.GetValue("MachineGuid") as string, out var guid) || guid == Guid.Empty ||
            System.Text.Encoding.ASCII.GetString(ReadSmall(marker, 128)).Trim() != $"G5-ROLLBACK {guid:D}")
            throw new InvalidOperationException("No matching authorization marker for this guest.");
        DirectoryOnGuest(InstalledRoot);
        DirectoryOnGuest(Path.GetTempPath());
        DirectoryOnGuest(AppContext.BaseDirectory);
    }

    internal static string DirectoryOnGuest(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
        var directory = new DirectoryInfo(path);
        string drive = directory.Root.FullName;
        if (drive.Length != 3 || !string.Equals(drive, Path.GetPathRoot(Environment.SystemDirectory),
                StringComparison.OrdinalIgnoreCase) || new DriveInfo(drive).DriveType != DriveType.Fixed)
            throw new InvalidDataException();
        for (var current = directory; current != null; current = current.Parent)
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
        return directory.FullName;
    }

    internal static FileStream OpenLocal(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException();
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal static byte[] ReadSmall(string path, int maxBytes)
    {
        using var file = OpenLocal(path);
        if (file.Length < 1 || file.Length > maxBytes) throw new InvalidDataException();
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static void RequireIdle()
    {
        // Never stop the user's desktop or any worker. Reject a running
        // application, including an independently running capture runtime.
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string name = process.ProcessName;
                if (name.StartsWith("InfiniteGPU.", StringComparison.OrdinalIgnoreCase) &&
                    process.Id != Environment.ProcessId || name.Equals("python", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Desktop, worker or capture process still running.");
            }
        }
    }
}
