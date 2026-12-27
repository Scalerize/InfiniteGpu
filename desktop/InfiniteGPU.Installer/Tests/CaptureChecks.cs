using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Installer.Domain;
using InfiniteGPU.Installer.Infrastructure;

internal static class CaptureChecks
{
    private const string Runtime = @"Capture\Runtime\";
    private const string Index = @"Capture\runtime.index";
    private const string Digest = @"Capture\runtime.sha256";
    private static readonly string[] Startup = ["desktop.py", "python.exe", "python312.dll", "python312._pth"];

    internal static void CheckInventory(Payload template)
    {
        Payload FileAt(string path, int size, string hash) =>
            template with { Source = path, Path = path, Size = size, Sha256 = hash };
        Payload Synthetic(string path, byte[] bytes) => FileAt(path, bytes.Length, Hash(bytes));
        var native = VisualCppRuntime.Copies().Select(c => FileAt(c.Path, c.File.Size, c.File.Digest))
            .Append(Synthetic(VisualCppRuntime.Notice, VisualCppRuntime.NoticeBytes())).ToArray();
        var modules = CaptureRuntime.Libraries().Select(c => FileAt(c.Path, c.File.Size, c.File.Digest)).ToArray();
        var startup = Startup.Select(name => Synthetic(Runtime + name, [42])).ToArray();
        var image = modules.Concat(startup).ToArray();
        if (native.Length != 12 || VisualCppRuntime.FilesToAuthenticate(native).Count != 4 ||
            modules.Length != 4 || VisualCppRuntime.FilesToAuthenticate(Indexed(image)).Count != 7)
            throw new InvalidDataException("Incorrect native or embedded runtime identity count.");

        Reject(native.Concat(image));
        Reject(Indexed(image).Where(p => p.Path != Index));
        Reject(Indexed(image).Select(p => p.Path == Digest ? p with { Sha256 = new string('0', 64) } : p));
        Reject(Indexed(image).Append(Synthetic(Runtime + "unlisted.py", [42])));
        Reject(Indexed(image).Select(p => p.Path == startup[0].Path ? p with { Size = 0 } : p));
        Reject(Indexed(image.Where(p => p.Path != startup[0].Path)));
        Reject(Indexed(image.Append(Synthetic(Runtime + "vcruntime140d.dll", [1]))));
        Reject(Indexed(image).Append(modules[0] with { Path = @"Language\other\vcruntime140.dll" }));
        foreach (var library in modules)
        {
            // Even a freshly reindexed substitution must fail the independent pins.
            Reject(Indexed(image.Where(p => p.Path != library.Path)));
            Reject(Indexed(image.Select(p => p == library ? p with { Sha256 = new string('0', 64) } : p)));
            Reject(Indexed(image.Select(p => p == library ? p with { Size = p.Size + 1 } : p)));
            Reject(Indexed(image.Select(p => p == library ? p with { Path = Runtime + "other\\" + Path.GetFileName(p.Path) } : p)));
        }

        IEnumerable<Payload> Indexed(IEnumerable<Payload> rows)
        {
            var files = rows.ToArray();
            var index = IndexBytes(files);
            return native.Concat(files).Append(Synthetic(Index, index)).Append(Synthetic(Digest, Proof(index)));
        }

        static void Reject(IEnumerable<Payload> files)
        {
            try { VisualCppRuntime.FilesToAuthenticate(files); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("An invalid capture inventory was accepted.");
        }
    }

    // Explicit, offline test. Build this test executable with the new desktop FileVersion.
    // Validate the entire real image, then check a small temporary MSI against the
    // previous release. Never install or launch either package.
    internal static void CheckInstallation(string image, string native, string previous)
    {
        using var scratch = new Workspace();
        string folder = Path.Combine(scratch.Root, "input");
        Directory.CreateDirectory(Path.Combine(folder, "Assets"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "InfiniteGPU.Installer.Tests.exe"),
            Path.Combine(folder, Product.Executable));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "logo-blue.ico"), Path.Combine(folder, Product.Icon));
        File.WriteAllText(Path.Combine(folder, @"Assets\ErrorPage.html"), "<p>Example</p>");
        foreach (string path in VisualCppRuntime.Copies().Select(c => c.Path).Append(VisualCppRuntime.Notice))
            Copy(native, path);
        var reader = new PackageSource();
        var baseline = reader.Read(folder);
        if (!VisualCppRuntime.Required(baseline.Version))
            throw new InvalidDataException("Build the fixture with the release FileVersion.");
        CheckInventory(baseline.Files[0]);
        VisualCppRuntime.Verify(baseline);
        var capture = Directory.EnumerateFiles(image, "*", SearchOption.AllDirectories).Select(path =>
        {
            using var stream = File.OpenRead(path);
            return baseline.Files[0] with
            {
                Source = path, Path = Path.Combine("Capture", Path.GetRelativePath(image, path)),
                Size = checked((int)stream.Length), Sha256 = Convert.ToHexString(SHA256.HashData(stream))
            };
        }).ToArray();
        VisualCppRuntime.Verify(baseline with { Files = [.. baseline.Files, .. capture] });

        var included = CaptureRuntime.Libraries().Select(c => c.Path)
            .Concat(Startup.Select(name => Runtime + name)).ToHashSet(StringComparer.Ordinal);
        var subset = capture.Where(p => included.Contains(p.Path)).ToArray();
        foreach (var file in subset) Copy(image, file.Path["Capture\\".Length..], "Capture");
        var proof = IndexBytes(subset);
        File.WriteAllBytes(Path.Combine(folder, Index), proof);
        File.WriteAllBytes(Path.Combine(folder, Digest), Proof(proof));
        var miniature = reader.Read(folder);
        var windows = new WindowsPackage();
        string msi = Path.Combine(scratch.Root, miniature.FileName);
        windows.Build(miniature, msi);
        windows.Verify(miniature, msi, previous);
        Console.WriteLine($"Verified {capture.Length} capture files, pinned runtime copies and MSI upgrade to {miniature.Version}.");

        void Copy(string source, string path, string destination = "")
        {
            string target = Path.Combine(folder, destination, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(source, path), target);
        }
    }

    private static byte[] IndexBytes(IEnumerable<Payload> files) => Encoding.UTF8.GetBytes(string.Concat(
        files.Select(p => FormattableString.Invariant(
            $"{p.Sha256.ToLowerInvariant()} {p.Size} {p.Path[Runtime.Length..].Replace('\\', '/')}\n"))
            .Order(StringComparer.Ordinal)));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static byte[] Proof(byte[] index) => Encoding.ASCII.GetBytes(Hash(index).ToLowerInvariant());
}
