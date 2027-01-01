using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Infrastructure;

/// <summary>Collect the actual published dependencies without network access or loading their assemblies.</summary>
internal static class ThirdPartyNotices
{
    internal static int Collect(string publish, string packageCache)
    {
        if (!Directory.Exists(publish) || !Directory.Exists(packageCache))
            throw new DirectoryNotFoundException("Missing published application or NuGet cache.");
        string destination = Path.Combine(publish, "ThirdPartyNotices");
        if (Directory.Exists(destination)) throw new IOException("Third-party notices already exist.");
        string work = Path.Combine(publish, $".notices-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Notices")))
                File.Copy(file, Path.Combine(work, Path.GetFileName(file)));

            List<string> manifests =
            [
                Path.ChangeExtension(Product.Executable, ".deps.json"),
                @"Training\InfiniteGPU.Training.Worker.deps.json",
                @"Language\InfiniteGPU.Node.deps.json"
            ];
            const string python = @"Python\InfiniteGPU.Python.Worker";
            if (File.Exists(Path.Combine(publish, python + ".exe")) ||
                File.Exists(Path.Combine(publish, python + ".deps.json")))
                manifests.Add(python + ".deps.json");
            // The installed app shares a folder with the desktop. A self-extracting bundle uses Inference.
            foreach (string folder in new[] { "", "Inference" })
            {
                string worker = Path.Combine(folder, "InfiniteGPU.Inference.Worker");
                if (File.Exists(Path.Combine(publish, worker + ".exe")) ||
                    File.Exists(Path.Combine(publish, worker + ".deps.json")))
                    manifests.Add(worker + ".deps.json");
            }
            var packages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string manifest in manifests)
            {
                using var input = File.OpenRead(Path.Combine(publish, manifest));
                using var document = JsonDocument.Parse(input);
                foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject())
                {
                    if (library.Value.GetProperty("type").GetString() is not ("package" or "runtimepack")) continue;
                    packages.Add(library.Name.StartsWith("runtimepack.", StringComparison.OrdinalIgnoreCase)
                        ? library.Name["runtimepack.".Length..] : library.Name);
                }
            }

            var index = new StringBuilder("InfiniteGPU Desktop\nThird-party packages in the published dependency manifests\n");
            foreach (string identity in packages) CollectPackage(identity, packageCache, work, index);
            File.WriteAllText(Path.Combine(work, "Index.txt"), index.ToString(), new UTF8Encoding(false));
            Directory.Move(work, destination);
            return packages.Count;
        }
        finally
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }

    private static void CollectPackage(string identity, string cache, string work, StringBuilder index)
    {
        string[] fields = identity.Split('/');
        if (fields.Length != 2 || fields.Any(part => part.Length == 0 || !char.IsAsciiLetterOrDigit(part[0])
            || part.EndsWith('.') || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or '+'))))
            throw new InvalidDataException($"Invalid NuGet dependency {identity}.");
        string id = fields[0], version = fields[1];
        string source = Path.Combine(cache, id.ToLowerInvariant(), version.ToLowerInvariant());
        string specification = Path.Combine(source, id.ToLowerInvariant() + ".nuspec");
        if (!File.Exists(specification))
            throw new FileNotFoundException($"Missing NuGet metadata for {identity}. Restore the published dependency first.");
        var metadata = XDocument.Load(specification).Root?.Elements().Single(node => node.Name.LocalName == "metadata")
            ?? throw new InvalidDataException($"Invalid NuGet metadata for {identity}.");
        XNamespace ns = metadata.Name.Namespace;
        var license = metadata.Element(ns + "license");
        var repository = metadata.Element(ns + "repository");
        index.AppendLine().AppendLine(identity).AppendLine($"https://www.nuget.org/packages/{id}/{version}");
        foreach (var key in new[] { "authors", "copyright", "license", "licenseUrl", "projectUrl" })
            if (metadata.Element(ns + key)?.Value is { Length: > 0 } value && value != "https://aka.ms/deprecateLicenseUrl")
                index.AppendLine($"{key} = {value}");
        if (repository?.Attribute("url")?.Value is { Length: > 0 } url)
            index.AppendLine($"repository = {url} {repository.Attribute("commit")?.Value}");

        // Some WinUI distributions carry separate runtime and tool notices with identical names.
        // Retain their relative paths so both notices survive packaging.
        var files = Directory.EnumerateFiles(source, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }).Where(IsNotice).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (license?.Attribute("type")?.Value == "file")
        {
            string path = Path.GetFullPath(license.Value, source);
            if (!path.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new InvalidDataException($"Missing or invalid bundled license for {identity}.");
            files.Add(path);
        }
        string output = Path.Combine(work, $"{id}.{version}");
        foreach (string file in files.Order(StringComparer.OrdinalIgnoreCase))
        {
            string copy = Path.Combine(output, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
            index.AppendLine($"document = {Path.GetRelativePath(work, copy)}");
        }
    }

    private static bool IsNotice(string file)
    {
        string name = Path.GetFileName(file).Replace("-", "").Replace("_", "").ToLowerInvariant();
        return name.StartsWith("license", StringComparison.Ordinal) || name.StartsWith("licence", StringComparison.Ordinal)
            || name.StartsWith("notice", StringComparison.Ordinal) || name.StartsWith("copying", StringComparison.Ordinal)
            || name.StartsWith("thirdpartynotice", StringComparison.Ordinal);
    }
}
