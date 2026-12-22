using System.IO.Compression;
using System.Security.Cryptography;

namespace InfiniteGPU.Installer.Infrastructure;

/// <summary>Build time only. The Windows application and MSI have no package downloader.</summary>
internal static class VisualCppPackage
{
    // Visual Studio 2026 RTW catalog, Microsoft.VC.14.52.CRT.Redist.X64.base 14.52.37029.
    // The catalog's size is an upper bound. The digest covers the exact downloaded bytes.
    private const int MaximumSize = 3_394_118;
    private const string Digest = "40d09d7e3ee369b84c7fb47cb76e773c54f2614e24d72fbcbf38a3821f67f86b";
    private const string Url = "https://download.visualstudio.microsoft.com/download/pr/" +
        "aad09a18-fd5d-45d3-91e5-9fc87e932d9f/" + Digest + "/Microsoft.VC.14.52.CRT.Redist.X64.base.vsix";
    private const string Prefix = "Contents/VC/Redist/MSVC/14.52.37025/x64/Microsoft.VC145.CRT/";

    internal static async Task StageAsync(string publish, string? archive)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem)
            throw new PlatformNotSupportedException("The Visual C++ package requires Windows x64.");
        string root = Path.GetFullPath(publish);
        bool pipelines = Directory.Exists(Path.Combine(root, "Pipelines"));
        CheckFolders(root, pipelines);
        var copies = VisualCppRuntime.Copies(pipelines).ToArray();
        foreach (string relative in copies.Select(c => c.Path).Append(VisualCppRuntime.Notice))
        {
            string target = Path.Combine(root, relative);
            if (Path.GetRelativePath(root, target) != relative || Path.IsPathRooted(relative) ||
                Directory.Exists(target) || File.Exists(target))
                throw new IOException($"Expected an unused app-local destination. {relative}");
        }

        byte[] source = archive is null ? await DownloadAsync() : ReadArchive(archive);
        if (!Convert.ToHexString(SHA256.HashData(source)).Equals(Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Visual C++ archive differs from the pinned Microsoft catalog.");

        using var scratch = new Workspace();
        using var zip = new ZipArchive(new MemoryStream(source, writable: false), ZipArchiveMode.Read);
        foreach (var file in VisualCppRuntime.Libraries)
        {
            // No archive path is used as a destination. Ignore the debug and unrelated libraries.
            var entry = zip.Entries.SingleOrDefault(e => e.FullName == Prefix + file.Name);
            if (entry == null || entry.Length != file.Size)
                throw new InvalidDataException($"Missing or invalid app-local source for {file.Name}.");
            using var input = entry.Open();
            var bytes = new byte[file.Size];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1 || Convert.ToHexString(SHA256.HashData(bytes)) != file.Digest)
                throw new InvalidDataException($"Unexpected Visual C++ bytes for {file.Name}.");
            string staged = Path.Combine(scratch.Root, file.Name);
            File.WriteAllBytes(staged, bytes);
            VisualCppTrust.Verify(staged);
        }

        // All signatures are valid before the first copy. File.Copy and CreateNew never overwrite
        // a bundler-provided runtime, a previous notice or an unexpected file.
        CheckFolders(root, pipelines);
        foreach (var copy in copies)
            File.Copy(Path.Combine(scratch.Root, copy.File.Name), Path.Combine(root, copy.Path));
        using var notice = new FileStream(Path.Combine(root, VisualCppRuntime.Notice), FileMode.CreateNew, FileAccess.Write);
        notice.Write(VisualCppRuntime.NoticeBytes());
    }

    private static void CheckFolders(string root, bool pipelines)
    {
        if (root.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("Use a local publication folder.");
        string[] folders = ["", "Training", "Language", "ThirdPartyNotices"];
        foreach (string child in pipelines ? folders.Append("Pipelines") : folders)
        {
            var directory = new DirectoryInfo(Path.Combine(root, child));
            for (var current = directory; current != null; current = current.Parent)
            {
                if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Expected physical publication directories for the Visual C++ runtime.");
            }
        }
    }

    private static byte[] ReadArchive(string archive)
    {
        var file = new FileInfo(archive);
        if (file.FullName.StartsWith(@"\\", StringComparison.Ordinal) || !file.Exists ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("The Visual C++ archive must be a regular local file.");
        using var input = file.OpenRead();
        if (input.Length is <= 0 or > MaximumSize) throw new InvalidDataException("Invalid Visual C++ archive size.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static async Task<byte[]> DownloadAsync()
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(1),
            MaxResponseContentBufferSize = MaximumSize
        };
        return await http.GetByteArrayAsync(Url);
    }
}
