using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Installer.Application;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Infrastructure;

internal sealed class PackageSource : IPackageSource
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
        if (paths.Length > 32767 || paths.Distinct(WindowsNames).Count() != paths.Length)
            throw new InvalidDataException("Too many files or conflicting Windows paths.");
        var executables = paths.Where(p => WindowsNames.Equals(p, Product.Executable)
            || WindowsNames.Equals(p, Product.LegacyExecutable)).ToArray();
        if (executables.Length != 1)
            throw new InvalidDataException($"Publish exactly one of {Product.Executable} and {Product.LegacyExecutable}.");
        string executable = executables.Single();
        ValidateExecutable(Path.Combine(root, executable));
        var names = new ShortNames(paths);
        var folders = BuildFolders(paths, names);
        var files = new List<Payload>(paths.Length);
        int index = 0;
        foreach (string path in paths)
        {
            string full = Path.Combine(root, path);
            bool main = path == executable;
            var parent = Path.GetDirectoryName(path)!;
            int sequence = ++index;
            var file = new FileInfo(full);
            if (file.Length > int.MaxValue)
                throw new InvalidDataException($"File is too large for Windows Installer. {path}");
            using var stream = file.OpenRead();
            var metadata = ReadMetadata(full);
            files.Add(new Payload(full, path, names.Allocate(Path.GetFileName(path)),
                main ? "MainExe" : Product.Identifier("F", path),
                main ? "MainExeComponent" : Product.Identifier("C", path),
                WindowsNames.Equals(path, Product.LegacyExecutable) ? Product.LegacyMainCode : Product.StableCode("File", path),
                parent.Length == 0 ? Product.InstallFolder : Product.Identifier("D", parent),
                (int)stream.Length, sequence, Convert.ToHexString(SHA256.HashData(stream)),
                metadata.Version, metadata.Language, metadata.Hash));
        }
        var app = files.Single(f => f.Id == "MainExe");
        if (!Version.TryParse(app.Version, out var version))
            throw new InvalidDataException("The desktop executable lacks a numeric FileVersion.");
        Product.ValidateVersion(version, Product.LastLegacy);
        var icon = files.SingleOrDefault(f => WindowsNames.Equals(f.Path, Product.Icon))
            ?? throw new InvalidDataException($"Missing application icon {Product.Icon}.");
        if (icon.Size < 22 || !files.Any(f => WindowsNames.Equals(f.Path, @"Assets\ErrorPage.html") && f.Size > 0))
            throw new InvalidDataException("The published application must include its icon and error page.");
        return new Package(version, folders, files, Split(files), icon);
    }

    private static IEnumerable<string> ReadFiles(DirectoryInfo directory)
    {
        foreach (var child in directory.EnumerateFileSystemInfos())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Links cannot be included in an MSI. {child.FullName}");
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

    private static List<PackageFolder> BuildFolders(string[] paths, ShortNames names)
    {
        var result = new List<PackageFolder>();
        var known = new HashSet<string>(WindowsNames);
        foreach (string path in paths)
        {
            string parent = "";
            foreach (string name in Path.GetDirectoryName(path)!.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                string child = Path.Combine(parent, name);
                if (known.Add(child))
                    result.Add(new PackageFolder(Product.Identifier("D", child),
                        parent.Length == 0 ? Product.InstallFolder : Product.Identifier("D", parent),
                        names.Allocate(name, directory: true)));
                parent = child;
            }
        }
        return result;
    }

    private sealed class ShortNames(string[] paths)
    {
        private readonly HashSet<string> _reserved = paths.SelectMany(p => p.Split('\\')).ToHashSet(WindowsNames);
        private int _next;

        public string Allocate(string name, bool directory = false)
        {
            string extension = directory ? "" : Path.GetExtension(name);
            string suffix = extension.Length is >= 2 and <= 4 && extension.Skip(1).All(char.IsAsciiLetterOrDigit)
                ? extension.ToUpperInvariant() : "";
            string alias;
            do { alias = $"{(directory ? 'D' : 'F')}~{++_next:X6}{suffix}"; } while (!_reserved.Add(alias));
            if (name.Length + alias.Length + 1 > 255 || name.EndsWith('.') || name.EndsWith(' '))
                throw new InvalidDataException($"Unsupported Windows Installer name. {name}");
            return alias + "|" + name;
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

    private static (string? Version, string? Language, int[]? Hash) ReadMetadata(string path)
    {
        var version = new StringBuilder(256);
        var language = new StringBuilder(256);
        uint v = 256, l = 256;
        uint result = MsiNative.MsiGetFileVersion(path, version, ref v, language, ref l);
        // Localized WinUI binaries can have hundreds of language resources. Windows reports
        // the required lengths without the trailing null character in ERROR_MORE_DATA.
        if (result == 234 && v <= 65535 && l <= 65535)
        {
            v = Math.Max(256u, v + 1);
            l = Math.Max(256u, l + 1);
            version = new StringBuilder((int)v);
            language = new StringBuilder((int)l);
            result = MsiNative.MsiGetFileVersion(path, version, ref v, language, ref l);
        }
        if (result == 0 && version.Length > 0)
        {
            string locale = FileLanguage(language.ToString());
            return (version.ToString(), locale, null);
        }
        // Unversioned files use the Windows Installer hash, independently of release SHA-256.
        if (result is not (0 or 1006 or 13))
            MsiNative.Check(result, $"Reading file version of {path}");
        int[] hash = [20, 0, 0, 0, 0];
        MsiNative.Check(MsiNative.MsiGetFileHash(path, 0, hash), $"Reading file hash of {path}");
        return (null, null, hash[1..]);
    }

    internal static string FileLanguage(string languages)
    {
        if (languages.Length == 0) return "0";
        if (languages.Length <= 20) return languages;
        // The standard File.Language column allows 20 characters. Preserve the package
        // language when present and never split an identifier at the column boundary.
        string[] ids = languages.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new StringBuilder(20);
        foreach (string id in ids.Distinct().OrderByDescending(id => id == Product.Locale))
        {
            if (result.Length + id.Length + (result.Length == 0 ? 0 : 1) > 20) break;
            if (result.Length != 0) result.Append(',');
            result.Append(id);
        }
        return result.Length == 0 ? "0" : result.ToString();
    }

    internal static List<Cabinet> Split(IReadOnlyList<Payload> files, int limit = 384 * 1024 * 1024)
    {
        var result = new List<Cabinet>();
        List<Payload> group = [];
        long size = 0;
        foreach (var file in files)
        {
            if (group.Count > 0 && (size + file.Size > limit || group.Count >= 2048))
            {
                result.Add(new Cabinet(result.Count + 1, group));
                group = [];
                size = 0;
            }
            group.Add(file);
            size += file.Size;
        }
        if (group.Count > 0) result.Add(new Cabinet(result.Count + 1, group));
        return result;
    }
}
