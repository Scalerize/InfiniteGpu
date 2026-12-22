using System.IO.Compression;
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
    internal string Executable { get; }
    internal string DirectoryPath { get; }

    internal WorkerImage(string file, SecurityIdentifier identity)
    {
        if (!Path.IsPathFullyQualified(file) || !File.Exists(file) ||
            (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new FileNotFoundException("Missing local worker executable.");
        file = Path.GetFullPath(file);
        string parent = Path.GetDirectoryName(file)!;
        bool packaged = Path.GetFileName(file) == "InfiniteGPU.Pipelines.zip";
        IsPipeline = packaged || Path.GetFileName(file) == "python.exe";
        if (!packaged && IsInstalled(file))
        {
            DirectoryPath = parent;
            Executable = file;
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
            if (IsPipeline)
            {
                // The package and entry point are part of the signed MSI. Model files are staged separately.
                ZipFile.ExtractToDirectory(file, DirectoryPath, overwriteFiles: false);
                File.Copy(Path.Combine(parent, "worker.py"), Path.Combine(DirectoryPath, "worker.py"), false);
                Executable = Path.Combine(DirectoryPath, "python.exe");
                if (!File.Exists(Executable)) throw new IOException("Incomplete offline runtime.");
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
        // Only the private runtime archive creates subdirectories. Never follow links outside this root.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                copy.Refresh();
                if (!copy.Exists) return;
                if ((copy.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Unexpected worker image directory.");
                if (IsPipeline)
                {
                    if (!Path.GetFullPath(copy.FullName).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetTempPath())
                        + Path.DirectorySeparatorChar + "InfiniteGPU-Code-", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Unexpected worker image root.");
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
