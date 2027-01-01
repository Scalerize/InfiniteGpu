using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Infrastructure;

internal sealed class PackageSource
{
    private static readonly StringComparer WindowsNames = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> PrivateExtensions = new(WindowsNames)
    {
        ".pfx", ".p12", ".pem", ".key", ".snk", ".publishsettings", ".pubxml", ".user", ".bacpac"
    };

    public Package Read(string source)
    {
        string root = Path.GetFullPath(source);
        var directory = new DirectoryInfo(root);
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new DirectoryNotFoundException("The publication must be a physical directory.");
        var paths = ReadFiles(directory).Select(file => Path.GetRelativePath(root, file))
            .OrderBy(file => file, WindowsNames).ToArray();
        if (paths.Any(path => path.StartsWith(@"Pipelines\", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A legacy pipeline runtime was found. Publish the .NET workers into a clean folder.");
        if (paths.Distinct(WindowsNames).Count() != paths.Length)
            throw new InvalidDataException("Conflicting Windows paths.");
        ValidateExecutable(Path.Combine(root, Product.Executable));
        var files = new List<Payload>(paths.Length);
        foreach (var path in paths)
        {
            string full = Path.Combine(root, path);
            using var stream = File.OpenRead(full);
            files.Add(new Payload(full, path, checked((int)stream.Length), Convert.ToHexString(SHA256.HashData(stream))));
        }
        var icon = files.SingleOrDefault(f => WindowsNames.Equals(f.Path, Product.Icon))
            ?? throw new InvalidDataException($"Missing application icon {Product.Icon}.");
        if (icon.Size < 22 || !files.Any(f => WindowsNames.Equals(f.Path, @"Assets\ErrorPage.html") && f.Size > 0))
            throw new InvalidDataException("The published application must include its icon and error page.");
        return new Package(files);
    }

    private static IEnumerable<string> ReadFiles(DirectoryInfo directory)
    {
        foreach (var child in directory.EnumerateFileSystemInfos())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Links cannot be included in a release. {child.FullName}");
            if (child is DirectoryInfo subdirectory)
            {
                foreach (string path in ReadFiles(subdirectory)) yield return path;
            }
            else
            {
                // Refuse common local credentials and database exports before opening any payload.
                if (PrivateExtensions.Contains(child.Extension) || WindowsNames.Equals(child.Name, "secrets.json") ||
                    WindowsNames.Equals(child.Name, ".env") || child.Name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Possible private material in the publication. {child.Name}");
                yield return child.FullName;
            }
        }
    }

    private static void ValidateExecutable(string path)
    {
        using var stream = File.OpenRead(path);
        using var image = new PEReader(stream);
        var header = image.PEHeaders.CoffHeader;
        if (header.Machine != Machine.Amd64 || !header.Characteristics.HasFlag(Characteristics.ExecutableImage)
            || header.Characteristics.HasFlag(Characteristics.Dll))
            throw new InvalidDataException("The main executable must be a Windows x64 application.");
    }
}
