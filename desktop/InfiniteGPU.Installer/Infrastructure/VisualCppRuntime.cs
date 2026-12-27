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

    internal static IEnumerable<(string Path, Library File)> Copies()
    {
        foreach (var file in Libraries)
        {
            yield return (file.Name, file);
            yield return (Path.Combine("Training", file.Name), file);
            if (file.Language) yield return (Path.Combine("Language", file.Name), file);
        }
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
        foreach (string source in FilesToAuthenticate(package.Files)) VisualCppTrust.Verify(source);
    }

    internal static IReadOnlyCollection<string> FilesToAuthenticate(IEnumerable<Payload> payloads)
    {
        var expected = Copies().ToDictionary(item => item.Path, item => item.File, StringComparer.OrdinalIgnoreCase);
        var files = payloads.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        if (CaptureRuntime.VerifyIfPresent(files))
            foreach (var (path, file) in CaptureRuntime.Libraries()) expected.Add(path, file);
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
        var distinct = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, file) in expected)
        {
            if (!files.TryGetValue(path, out var item) || item.Size != file.Size || item.Sha256 != file.Digest)
                throw new InvalidDataException($"Missing or altered Microsoft Visual C++ runtime. {path}");
            distinct.TryAdd(file.Digest, item.Source);
        }
        if (!files.TryGetValue(Notice, out var notice) ||
            notice.Sha256 != Convert.ToHexString(SHA256.HashData(NoticeBytes())))
            throw new InvalidDataException("Missing or altered Microsoft Visual C++ redistributable notice.");
        return distinct.Values;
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
