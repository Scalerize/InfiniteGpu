using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Installer.Domain;
using Library = InfiniteGPU.Installer.Infrastructure.VisualCppRuntime.Library;

namespace InfiniteGPU.Installer.Infrastructure;

/// <summary>Verify the installed converter against the bytes already measured by PackageSource.</summary>
internal static class CaptureRuntime
{
    private const string Root = @"Capture\";
    private const string Runtime = Root + @"Runtime\";
    private const string Index = Root + "runtime.index";
    private const string Digest = Root + "runtime.sha256";

    // The pinned CPython 3.12.10 archive and NumPy / ml_dtypes wheels already
    // carry these Microsoft binaries. Do not stage a second copy over them.
    private static readonly Library WheelLibrary = new(
        "msvcp140-a4c2229bdc2a2a630acdc095b4d86008.dll", 575056,
        "A4C2229BDC2A2A630ACDC095B4D86008E5C3E3BC7773174354F3DA4F5BEB9CDE", false);

    internal static IEnumerable<(string Path, Library File)> Libraries()
    {
        var crt = new Library("vcruntime140.dll", 120400,
            "052AD6A20D375957E82AA6A3C441EA548D89BE0981516CA7EB306E063D5027F4", false);
        var exception = new Library("vcruntime140_1.dll", 49776,
            "6A99BC0128E0C7D6CBBF615FCC26909565E17D4CA3451B97F8987F9C6ACBC6C8", false);
        yield return (Runtime + crt.Name, crt);
        yield return (Runtime + exception.Name, exception);
        yield return (Runtime + @"packages\numpy.libs\" + WheelLibrary.Name, WheelLibrary);
        yield return (Runtime + @"packages\ml_dtypes.libs\" + WheelLibrary.Name, WheelLibrary);
    }

    internal static bool VerifyIfPresent(IReadOnlyDictionary<string, Payload> files)
    {
        var image = files.Values.Where(p => p.Path.StartsWith(Root, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (image.Length == 0) return false;
        if (!files.TryGetValue(Index, out var index) || index.Size is < 1 or > (16 << 20) ||
            !files.TryGetValue(Digest, out var proof) || proof.Size != 64)
            throw Invalid();
        foreach (string entry in new[] { "desktop.py", "python.exe", "python312.dll", "python312._pth" })
            if (!files.ContainsKey(Runtime + entry)) throw Invalid();

        // Recreate package_capture.py's canonical UTF-8 lines. This checks every
        // file, including the exact path casing, without opening the DLLs again.
        var lines = new List<string>(image.Length);
        long remaining = 2L << 30;
        foreach (var item in image)
        {
            if (item.Path is Index or Digest) continue;
            if (!item.Path.StartsWith(Runtime, StringComparison.Ordinal) || item.Size > remaining) throw Invalid();
            remaining -= item.Size;
            string path = item.Path[Runtime.Length..].Replace('\\', '/');
            string line = FormattableString.Invariant($"{item.Sha256.ToLowerInvariant()} {item.Size} {path}\n");
            if (line.Length > 1201 || path.Count(c => c == '/') > 48 || path.Any(char.IsControl)) throw Invalid();
            lines.Add(line);
        }
        lines.Sort(StringComparer.Ordinal);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string line in lines) sha.AppendData(Encoding.UTF8.GetBytes(line));
        if (Convert.ToHexString(sha.GetHashAndReset()) != index.Sha256 ||
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(index.Sha256.ToLowerInvariant()))) != proof.Sha256)
            throw Invalid();
        return true;
    }

    private static InvalidDataException Invalid() =>
        new("The capture runtime is incomplete or does not match its installed file index.");
}
