using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

internal static partial class AndroidPackage
{
    // The manifest alone is insufficient. Without this optimisation override, bundletool
    // can rewrite extractNativeLibs to false in a split while leaving a universal APK intact.
    internal static void RequireBundleExtraction(string configuration)
    {
        using var document = JsonDocument.Parse(configuration);
        // Protobuf JSON omits false by default. An empty object is an explicit opt-out,
        // whereas an absent object allows bundletool to apply its defaults.
        Require(document.RootElement.TryGetProperty("optimizations", out var optimizations) &&
            optimizations.ValueKind == JsonValueKind.Object &&
            optimizations.TryGetProperty("uncompressNativeLibraries", out var libraries) &&
            libraries.ValueKind == JsonValueKind.Object &&
            (!libraries.TryGetProperty("enabled", out var enabled) || enabled.ValueKind == JsonValueKind.False),
            "The bundle must disable native library uncompression for LiteRT split APKs.");
    }

    internal static void RequireNativeExtraction(XElement manifest) =>
        Require((string?)manifest.Element("application")?.Attribute(Android + "extractNativeLibs") is
            "true" or "(type 0x12)0xffffffff",
            "The installed app must expose packaged plugins through nativeLibraryDir.");

    // Accept one targeted set only. No installation, signing or device access is needed.
    internal static async Task VerifyPlaySplitsAsync(string bundle, string set, string tools, string javaHome,
        string bundleTool, string expectedCertificate, string report)
    {
        string Tool(string name) => Path.Combine(tools, OperatingSystem.IsWindows() ? name + ".exe" : name);
        string java = Path.Combine(javaHome, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
        string argument = "--bundle=" + Path.GetFullPath(bundle);
        RequireBundleExtraction(await RunAsync(java, "-jar", bundleTool, "dump", "config", argument));
        var source = XElement.Parse(await RunAsync(java, "-jar", bundleTool, "dump", "manifest", "--module=base", argument));
        RequireReleaseManifest(source);
        RequireNativeExtraction(source);
        const string product = "com.scalerize.infinitegpu";
        long code = (long?)source.Attribute(Android + "versionCode") ?? 0;
        string version = (string?)source.Attribute(Android + "versionName") ?? "";
        Require((string?)source.Attribute("package") == product && code > 0 && Version.TryParse(version, out _),
            "Unexpected Android package identity.");
        var permissions = RequireSharingManifest(source, product);
        using var original = ZipFile.OpenRead(bundle);
        using var archive = ZipFile.OpenRead(set);
        VerifyContents(original);
        VerifyContents(archive);
        var native = NativeInventory(original, "base/");
        RequireLiteRt(native, NoticeInventory(original, "base/"));
        var payloads = original.Entries.Where(entry => entry.Name != "" &&
            Regex.IsMatch(entry.FullName, @"^base/(assets/|lib/|dex/.*\.dex$)"))
            .ToDictionary(entry => entry.FullName[(entry.FullName.StartsWith("base/dex/", StringComparison.Ordinal) ? 9 : 5)..],
                StringComparer.Ordinal);
        int fileCount = payloads.Count;
        var parts = archive.Entries.Where(entry => entry.FullName != "toc.pb").ToArray();
        Require(archive.GetEntry("toc.pb") is { Length: > 0 } && parts.Length is >= 2 and <= 64 &&
            parts.All(entry => entry.Length is > 0 and <= (256L << 20) &&
                Regex.IsMatch(entry.FullName, @"\Asplits/base-[a-zA-Z0-9_+-]+\.apk\z")) &&
            archive.GetEntry("splits/base-master.apk") != null && archive.GetEntry("splits/base-arm64_v8a.apk") != null,
            "Expected one targeted base module and its ARM64 configuration.");

        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string temp = Path.GetTempFileName();
        try
        {
            foreach (var part in parts)
            {
                part.ExtractToFile(temp, overwrite: true);
                var cert = await SignerAsync(temp, tools, java);
                Require(cert.Equals(expectedCertificate, StringComparison.OrdinalIgnoreCase), "Unexpected split signer.");
                await RunAsync(Tool("zipalign"), "-c", "-P", "16", "4", temp);
                var badging = await RunAsync(Tool("aapt2"), "dump", "badging", temp);
                bool master = part.Name == "base-master.apk";
                string identity = $"package: name='{product}' versionCode='{code}' versionName=" +
                    (master ? $"'{version}'" : $"'' split='config.{part.Name[5..^4]}'");
                Require(badging.StartsWith(identity, StringComparison.Ordinal), "Split identity mismatch.");
                var tree = ParseManifestTree(await RunAsync(Tool("aapt2"), "dump", "xmltree", temp, "--file", "AndroidManifest.xml"));
                RequireReleaseManifest(tree);
                if (master)
                {
                    RequireNativeExtraction(tree);
                    RequireDrivers(tree.Element("application")!);
                    Require(RequireSharingManifest(tree, product).SequenceEqual(permissions), "Master split permissions changed.");
                }
                else Require(!tree.Elements().Any(e => e.Name.LocalName.StartsWith("uses-permission", StringComparison.Ordinal)) &&
                    !tree.Element("application")!.HasElements, "Unexpected split privileges or components.");

                using var apk = ZipFile.OpenRead(temp);
                VerifyContents(apk);
                CheckSplitPayloads(part.Name, apk, payloads);
                using var bytes = File.OpenRead(temp);
                hashes.Add(part.Name, Hash(bytes));
            }
        }
        finally { File.Delete(temp); }
        Require(payloads.Count == 0, "Some native libraries, dex files or assets were omitted from the split set.");
        using var bundleBytes = File.OpenRead(bundle);
        using var setBytes = File.OpenRead(set);
        var proof = new
        {
            package = product, version, versionCode = code, aabSha256 = Hash(bundleBytes), setSha256 = Hash(setBytes),
            signerCertificateSha256 = expectedCertificate.ToLowerInvariant(), signatureV3 = true, zipAlignedKiB = 16,
            extractNativeLibs = true, compressedNativeLibraries = native.Count, minimumLoadAlignmentByLibrary = native,
            verifiedPayloads = fileCount, permissions, apkSha256 = hashes
        };
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(proof, new JsonSerializerOptions { WriteIndented = true })
            + Environment.NewLine);
        Console.WriteLine($"PASS {parts.Length} signed splits, {native.Count} extractable ARM64 libraries, {fileCount} matching assets, dex and native files.");
    }

    private static void CheckSplitPayloads(string split, ZipArchive apk, Dictionary<string, ZipArchiveEntry> expected)
    {
        foreach (var entry in apk.Entries)
        {
            if (entry.Name == "" || !Regex.IsMatch(entry.FullName, @"^(assets/|lib/|.*\.dex$)")) continue;
            bool native = entry.FullName.StartsWith("lib/", StringComparison.Ordinal);
            Require(native ? split == "base-arm64_v8a.apk" && entry.CompressedLength < entry.Length :
                split == "base-master.apk", "Unexpected native compression or split placement.");
            Require(expected.Remove(entry.FullName, out var fromBundle) && fromBundle.Length == entry.Length,
                "Unexpected, duplicated or resized split payload.");
            using var source = fromBundle!.Open();
            using var actual = entry.Open();
            Require(Hash(source) == Hash(actual), "Split payload differs from the bundle.");
        }
    }
}
