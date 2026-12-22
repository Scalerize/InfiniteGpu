using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Installer.Infrastructure;

/// <summary>The native import closure of the desktop and its independent worker directories.</summary>
internal static class VisualCppRuntime
{
    internal sealed record Library(string Name, int Size, string Digest, bool Language);
    internal const string Notice = @"ThirdPartyNotices\Microsoft-Visual-Cpp.txt";

    internal static readonly Library[] Libraries =
    [
        new("msvcp140.dll", 652136, "59D325227321D52B9A523EA401CE6787A5D59F78229A0FF3A6F124E5D3445685", true),
        new("msvcp140_1.dll", 35696, "1C6522F4D005539109AA040F063659704BFDA94A224142F50942573CFBCF7EC9", false),
        new("vcruntime140.dll", 176488, "EB1EE979BF02324712346E5BDBFC59C785388BC50D18CC2688AAE4B0734915A0", true),
        new("vcruntime140_1.dll", 50544, "A14B4A42A2C6DF04D6D53A8340816023D953406F7F3D94996C7CAB30C414FF63", true)
    ];

    internal static bool Required(Version version) => version >= new Version(1, 1, 2);

    internal static IEnumerable<(string Path, Library File)> Copies(bool includePipelines = false)
    {
        foreach (var file in Libraries)
        {
            yield return (file.Name, file);
            yield return (Path.Combine("Training", file.Name), file);
            if (file.Language) yield return (Path.Combine("Language", file.Name), file);
            if (includePipelines && file.Name == "msvcp140.dll")
                yield return (Path.Combine("Pipelines", file.Name), file);
        }
    }

    // CPython 3.12.10 and the pinned NumPy and SentencePiece wheels carry signed runtimes.
    // Keep their wheel-specific import names and check the same digest and signer as app-local copies.
    private static IEnumerable<(string Path, Library File)> BundledLibraries()
    {
        const string packages = @"Pipelines\Lib\site-packages";
        Library runtime = new("vcruntime140.dll", 120400,
            "052AD6A20D375957E82AA6A3C441EA548D89BE0981516CA7EB306E063D5027F4", false);
        Library runtimeOne = new("vcruntime140_1.dll", 49776,
            "6A99BC0128E0C7D6CBBF615FCC26909565E17D4CA3451B97F8987F9C6ACBC6C8", false);
        Library cpp = new("msvcp140-a4c2229bdc2a2a630acdc095b4d86008.dll", 575056,
            "A4C2229BDC2A2A630ACDC095B4D86008E5C3E3BC7773174354F3DA4F5BEB9CDE", false);
        Library openMp = new("vcomp140-f96f3a14d88d8846f31f3ab38a490304.dll", 213072,
            "F96F3A14D88D8846F31F3AB38A490304CE7D6E4F70FAE4304C63E59C7AEA2D30", false);
        yield return (Path.Combine("Pipelines", runtime.Name), runtime);
        yield return (Path.Combine("Pipelines", runtimeOne.Name), runtimeOne);
        yield return (Path.Combine(packages, "numpy.libs", cpp.Name), cpp);
        yield return (Path.Combine(packages, "sentencepiece.libs", cpp.Name), cpp);
        yield return (Path.Combine(packages, "sentencepiece.libs", openMp.Name), openMp);
    }

    internal static byte[] NoticeBytes()
    {
        using var stream = typeof(VisualCppRuntime).Assembly.GetManifestResourceStream("VisualCppRuntimeNotice")
            ?? throw new InvalidDataException("Missing Microsoft Visual C++ notice in the installer builder.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return Encoding.UTF8.GetBytes(reader.ReadToEnd().ReplaceLineEndings("\n"));
    }

    internal static void Verify(Package package)
    {
        if (!Required(package.Version)) return;
        var pipelines = package.Version >= new Version(1, 2, 0);
        var expected = Copies(pipelines).ToDictionary(item => item.Path, item => item.File, StringComparer.OrdinalIgnoreCase);
        if (pipelines)
            foreach (var (path, library) in BundledLibraries()) expected.Add(path, library);
        var files = package.Files.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        foreach (string path in files.Keys)
        {
            string name = Path.GetFileName(path);
            if (path.Split('\\').Contains("debug_nonredist", StringComparer.OrdinalIgnoreCase) ||
                name.EndsWith(".vsix", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("vc_redist.", StringComparison.OrdinalIgnoreCase) ||
                IsRuntime(name) && !expected.ContainsKey(path))
                throw new InvalidDataException($"Unexpected Visual C++ component in the publication. {path}");
        }

        // All copies must match the pinned bytes. One Windows trust check per distinct image
        // is sufficient because cabinet verification also hashes each extracted copy.
        var verified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, file) in expected)
        {
            if (!files.TryGetValue(path, out var item) || item.Size != file.Size || item.Sha256 != file.Digest)
                throw new InvalidDataException($"Missing or altered Microsoft Visual C++ runtime. {path}");
            if (verified.Add(file.Digest)) VisualCppTrust.Verify(item.Source);
        }
        if (!files.TryGetValue(Notice, out var notice) ||
            notice.Sha256 != Convert.ToHexString(SHA256.HashData(NoticeBytes())))
            throw new InvalidDataException("Missing or altered Microsoft Visual C++ redistributable notice.");
    }

    private static bool IsRuntime(string name)
    {
        if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return false;
        return name.StartsWith("msvcp14", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("vcruntime14", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("concrt14", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("vccorlib14", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("vcomp14", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("vcamp14", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("libomp14", StringComparison.OrdinalIgnoreCase);
    }
}
