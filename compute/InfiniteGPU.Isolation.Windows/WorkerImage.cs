using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace InfiniteGPU.Desktop.Services;

/// <summary>
/// A normal MSI runs directly from Program Files. A build tree, a portable folder and a user's
/// profile are private: stage only runtime files in a new directory with per-worker read access.
/// No existing file, directory or Windows policy ever receives an access control entry.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WorkerImage : IDisposable
{
    private DirectoryInfo? _copy;
    internal bool IsPipeline { get; }
    internal bool IsCapture { get; }
    internal string Executable { get; }
    internal string DirectoryPath { get; }

    internal WorkerImage(string file, SecurityIdentifier identity, bool capture = false, CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(file) || !File.Exists(file) ||
            (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new FileNotFoundException("Missing local worker executable.");
        file = Path.GetFullPath(file);
        string parent = Path.GetDirectoryName(file)!;
        IsPipeline = Path.GetFileName(file).Equals("InfiniteGPU.Node.exe", StringComparison.OrdinalIgnoreCase);
        IsCapture = capture;
        if (IsInstalled(file) && (!capture || CaptureImage.IsLayout(file)))
        {
            Executable = capture ? CaptureImage.OpenLayout(file, null, ct) : file;
            DirectoryPath = Path.GetDirectoryName(Executable)!;
            return;
        }

        _copy = Directory.CreateTempSubdirectory("InfiniteGPU-Code-");
        try
        {
            var permissions = _copy.GetAccessControl();
            permissions.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
            _copy.SetAccessControl(permissions);
            DirectoryPath = _copy.FullName;
            if (capture)
            {
                Executable = CaptureImage.IsLayout(file)
                    ? CaptureImage.OpenLayout(file, DirectoryPath, ct)
                    : CaptureImage.Extract(file, DirectoryPath, ct);
                return;
            }
            string name = Path.GetFileNameWithoutExtension(file);
            Executable = Path.Combine(DirectoryPath, Path.GetFileName(file));
            foreach (var source in new DirectoryInfo(parent).EnumerateFiles())
            {
                if ((source.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (!IsRuntimeFile(source, name)) continue;
                source.CopyTo(Path.Combine(DirectoryPath, source.Name), false);
            }
            if (!File.Exists(Executable)) throw new IOException("Failed to stage isolated worker.");
        }
        catch { Dispose(); throw; }
    }

    private static bool IsRuntimeFile(FileInfo file, string name) =>
        file.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
        file.Extension.Equals(".winmd", StringComparison.OrdinalIgnoreCase) ||
        file.Extension.Equals(".pri", StringComparison.OrdinalIgnoreCase) ||
        file.Name.Equals(name + ".exe", StringComparison.OrdinalIgnoreCase) ||
        file.Name.Equals(name + ".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) ||
        file.Name.Equals(name + ".deps.json", StringComparison.OrdinalIgnoreCase) ||
        name == "InfiniteGPU.Training.Worker" && file.Name == "appsettings.json";

    internal static bool IsInstalled(string path) => Installed(path, Environment.SpecialFolder.ProgramFiles) ||
        Installed(path, Environment.SpecialFolder.ProgramFilesX86);

    private static bool Installed(string path, Environment.SpecialFolder folder)
    {
        string programs = Environment.GetFolderPath(folder);
        return programs.Length > 0 && path.StartsWith(Path.TrimEndingDirectorySeparator(programs) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        var copy = Interlocked.Exchange(ref _copy, null);
        if (copy == null) return;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                copy.Refresh();
                if (!copy.Exists) return;
                if ((copy.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unexpected worker image directory.");
                if (IsCapture)
                {
                    // This tree was created solely from the installed archive. The worker has read access only.
                    copy.Delete(recursive: true);
                    return;
                }
                foreach (var file in copy.EnumerateFiles())
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Unexpected worker image entry.");
                    if (file.IsReadOnly) file.IsReadOnly = false;
                    file.Delete();
                }
                copy.Delete(false);
                return;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 6)
            {
                Thread.Sleep(20 << attempt);
            }
        }
    }
}
