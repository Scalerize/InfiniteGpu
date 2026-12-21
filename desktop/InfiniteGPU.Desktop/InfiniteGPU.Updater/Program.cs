using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Desktop.Services.Updates;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Updater;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 0 || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var request = UpdateHandoff.Read(input);
            using var parent = Process.GetProcessById(request.ParentId);
            if (parent.StartTime.ToUniversalTime().Ticks != request.StartedUtc ||
                !string.Equals(parent.MainModule?.FileName, UpdateHandoff.DesktopPath, StringComparison.OrdinalIgnoreCase))
                return 2;

            var current = Version.Parse(FileVersionInfo.GetVersionInfo(UpdateHandoff.DesktopPath).FileVersion!);
            if (!Installed(current)) return 3;
            var release = ReleaseManifest.Verify(request.Metadata, request.Signature, ReleaseManifest.EmbeddedKey(), current);
            string path = request.PackagePath(UpdateHandoff.Cache, release);
            using var held = VerifyPackage(path, release);
            using var gate = new Mutex(false, UpdateHandoff.InstallGate, out bool created);
            if (!created) return 4;

            // Both processes hold a read lock. The old app can now release its files without a gap.
            output.WriteByte(UpdateHandoff.Ready);
            output.Flush();
            if (input.ReadByte() != UpdateHandoff.Commit || !parent.WaitForExit(90_000)) return 5;
            var result = Install(current, release, path);
            gate.Dispose();
            if (result == Outcome.Reboot)
            {
                WindowsInstaller.Notify("Windows needs a restart to finish updating InfiniteGPU. Restart your PC when convenient.");
                return 0;
            }
            if (result == Outcome.Unknown)
            {
                WindowsInstaller.Notify("The update could not be confirmed. Wait for Windows Installer to finish before reopening InfiniteGPU.");
                return 6;
            }
            Restart(result == Outcome.Restored);
            return 0;
        }
        catch (Exception)
        {
            // The desktop stays open until it receives Ready. Never execute an alternative path.
            return 7;
        }
    }

    private static FileStream VerifyPackage(string path, ReleaseManifest release)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Invalid package path.");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
        try
        {
            if (file.Length != release.Size ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(release.Sha256)))
                throw new InvalidDataException("Invalid update content.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private enum Outcome { Updated, Restored, Reboot, Unknown }

    private static Outcome Install(Version current, ReleaseManifest release, string path)
    {
        var target = Version.Parse(release.Version);
        uint? result;
        try { result = WindowsInstaller.Run(path, release.PackageUri); }
        catch (Exception) { result = 1602; } // A declined Windows prompt also leaves the previous version installed.
        if (result is 1641 or 3010) return Outcome.Reboot;

        // A successful shell request alone is insufficient. Verify the MSI registration and both entry files.
        if (result is null)
        {
            long deadline = Environment.TickCount64 + 600_000;
            do
            {
                if (Installed(target)) return Outcome.Updated;
                Thread.Sleep(1000);
            } while (Environment.TickCount64 < deadline);
            return Outcome.Unknown;
        }
        if (Installed(target)) return Outcome.Updated;
        return Installed(current) ? Outcome.Restored : Outcome.Unknown;
    }

    private static bool Installed(Version version)
    {
        try
        {
            const int installed = 5; // INSTALLSTATE_DEFAULT
            string code = Product.StableCode("Product", version.ToString(3));
            string host = UpdateHandoff.DesktopPath;
            return WindowsInstaller.ProductState(code) == installed &&
                   FileVersionInfo.GetVersionInfo(host).FileVersion == version.ToString() &&
                   FileVersionInfo.GetVersionInfo(Path.ChangeExtension(host, ".dll")).FileVersion == version.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void Restart(bool restored)
    {
        var start = new ProcessStartInfo(UpdateHandoff.DesktopPath)
        {
            WorkingDirectory = Path.GetDirectoryName(UpdateHandoff.DesktopPath)!,
            UseShellExecute = false
        };
        if (restored) start.ArgumentList.Add(UpdateHandoff.FailedArgument);
        try
        {
            using var app = Process.Start(start);
            if (app is not null) return;
        }
        catch (System.ComponentModel.Win32Exception) { }
        WindowsInstaller.Notify("Windows could not reopen InfiniteGPU. Open it from the Start menu.");
    }
}
