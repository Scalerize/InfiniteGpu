using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Application;

internal interface IPackageSource
{
    Package Read(string source);
}

internal interface IPackageWriter
{
    void Build(Package package, string destination);
    void Verify(Package package, string msi, string? previous);
}

internal sealed class InstallerService(IPackageSource source, IPackageWriter writer)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public string Build(string publish, string output, string? previous)
    {
        var target = new DirectoryInfo(output);
        if (target.Parent is null || IsInside(publish, target.FullName) || IsInside(target.FullName, publish))
            throw new ArgumentException("The release must be separate from the published application.");
        if (File.Exists(target.FullName) || target.Exists && (target.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || target.EnumerateFileSystemInfos().Any()))
            throw new IOException("The release directory must be new or empty. No file was replaced.");
        var package = source.Read(publish);
        target.Parent.Create();
        string stage = Path.Combine(target.Parent.FullName, $".InfiniteGPU-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            string msi = Path.Combine(stage, package.FileName);
            writer.Build(package, msi);
            writer.Verify(package, msi, previous);
            var info = Inspect(msi, package);
            using (var json = new FileStream(Path.Combine(stage, Product.Manifest), FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(json, info, Json);
            if (!Directory.Exists(target.FullName))
                Directory.Move(stage, target.FullName);
            else
            {
                // A caller may pre-create an empty output directory. Publish its manifest last.
                var result = Path.Combine(target.FullName, package.FileName);
                File.Move(msi, result);
                try { File.Move(Path.Combine(stage, Product.Manifest), Path.Combine(target.FullName, Product.Manifest)); }
                catch
                {
                    File.Move(result, msi);
                    throw;
                }
            }
            return $"Verified {package.Files.Count} files in {Path.Combine(target.FullName, package.FileName)}";
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    public string Verify(string publish, string msi, string? previous)
    {
        var package = source.Read(publish);
        if (Path.GetFileName(msi) != package.FileName)
            throw new InvalidDataException($"The MSI must be named {package.FileName}.");
        string manifest = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(msi))!, Product.Manifest);
        using var json = File.OpenRead(manifest);
        if (json.Length > 4096 || JsonSerializer.Deserialize<Release>(json, Json) != Inspect(msi, package))
            throw new InvalidDataException("The release manifest does not describe this MSI.");
        writer.Verify(package, msi, previous);
        return $"Verified {package.Files.Count} files in {msi}";
    }

    private static Release Inspect(string msi, Package package)
    {
        using var stream = File.OpenRead(msi);
        if (stream.Length is <= 0 or > int.MaxValue)
            throw new InvalidDataException("A single-file MSI must fit within 2 GiB.");
        return new Release(package.Version.ToString(4), package.FileName, stream.Length,
            Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
    }

    private static bool IsInside(string parent, string child)
    {
        string path = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(path) && path != ".." && !path.StartsWith(@"..\", StringComparison.Ordinal);
    }
}
