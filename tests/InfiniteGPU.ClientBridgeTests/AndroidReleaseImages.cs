using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.ClientBridge;

internal static partial class AndroidPackage
{
    // Verify the actual .NET 11 Android assembly store. A Release folder or the
    // presence of the JIT alone says nothing about trimming and precompilation.
    internal static void VerifyReleaseImages(string package, string intermediate, string framework, string report)
    {
        using var archive = ZipFile.OpenRead(package);
        string prefix = package.EndsWith(".aab", StringComparison.OrdinalIgnoreCase) ? "base/" : "";
        var store = archive.Entries.Single(e => e.FullName.StartsWith(prefix + "lib/", StringComparison.Ordinal) &&
            e.FullName.EndsWith("/libassembly-store.so", StringComparison.Ordinal));
        var abi = store.FullName.Split('/')[^2];
        Require(abi is "arm64-v8a" or "x86_64" && store.Length is > 0 and <= 128 << 20 &&
            archive.GetEntry($"{prefix}lib/{abi}/libcoreclr.so") != null &&
            archive.GetEntry($"{prefix}lib/{abi}/libclrjit.so") != null, "Missing CoreCLR runtime.");

        var path = Path.Combine(intermediate, "app_shared_libraries", abi, "assembly-store.so");
        Require(new FileInfo(path).Length <= store.Length && new FileInfo(path + ".manifest").Length <= 4 << 20,
            "Invalid assembly store size.");
        var payload = File.ReadAllBytes(path);
        var elf = new byte[checked((int)store.Length)];
        using (var stream = store.Open()) stream.ReadExactly(elf);
        Require(elf.AsSpan().StartsWith("\u007fELF"u8) && payload.Length >= 12 &&
            payload.AsSpan().StartsWith("XABA"u8) && elf.AsSpan().IndexOf(payload) >= 0,
            "The package and intermediate assembly stores differ.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<(int Start, int Size)>();
        string? profile = null;
        long expanded = 0;
        var output = Path.Combine(intermediate, "afterlink", abi);
        var row = new Regex(@"\bdo:(\d+) ds:(\d+) .* ((?:[A-Za-z0-9-]+/)?[A-Za-z0-9_.-]+\.dll)$",
            RegexOptions.NonBacktracking);
        foreach (var line in File.ReadLines(path + ".manifest"))
        {
            if (!line.EndsWith(".dll", StringComparison.Ordinal)) continue;
            var match = row.Match(line);
            Require(match.Success, "Unrecognized assembly manifest entry.");
            int position = int.Parse(match.Groups[1].Value), length = int.Parse(match.Groups[2].Value);
            var name = match.Groups[3].Value;
            Require(names.Add(name) && length > 12 && position <= payload.Length - length,
                "Duplicate or invalid assembly record.");
            files.Add((position, length));
            var record = payload.AsSpan(position, length);
            var size = BinaryPrimitives.ReadInt32LittleEndian(record[8..]);
            expanded += size;
            Require(record.StartsWith("XAZS"u8) && size is > 0 and <= 64 << 20 && expanded <= 256 << 20,
                "Invalid compressed assembly size or type.");
            using var raw = new MemoryStream(payload, position + 12, length - 12, false);
            using var decoded = new ZstandardStream(raw, CompressionMode.Decompress);
            var bytes = new byte[size];
            decoded.ReadExactly(bytes);
            var candidate = Path.Combine(output, name);
            Require(decoded.ReadByte() == -1 && new FileInfo(candidate).Length == size &&
                bytes.AsSpan().SequenceEqual(File.ReadAllBytes(candidate)),
                "The installed assembly differs from its post-link image.");
            if (name == "InfiniteGPU.Mobile.dll") profile = VerifyClientProfile(bytes);
        }
        int end = 0;
        foreach (var (start, size) in files.OrderBy(record => record.Start))
        {
            Require(start >= end, "Overlapping assembly records.");
            end = start + size;
        }
        const string composite = "InfiniteGPU.Mobile.r2r.dll";
        const string core = "System.Private.CoreLib.dll";
        var isolated = archive.GetEntry($"{prefix}lib/{abi}/libig_region_kernel.so");
        Require(profile != null && (prefix.Length == 0 || profile == "Connected") &&
            (profile != "Offline") == (isolated != null) &&
            (profile == "Isolated") == names.Contains("InfiniteGPU.MobileProof.dll"),
            "The deployed profile, local proof and native kernel must match.");
        if (isolated != null)
        {
            VerifyKernelExport(isolated);
            Require(names.Contains("InfiniteGPU.PhoneKernel.dll") && names.Contains("InfiniteGPU.MobileHardware.dll"),
                "The managed kernel contract and hardware library must accompany the isolated worker.");
        }
        Require(names.Count == BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(8)) &&
            names.Contains(composite) && names.Contains(core) && names.Contains("InfiniteGPU.Mobile.dll") &&
            names.Contains("InfiniteGPU.ClientBridge.dll"), "Incomplete client assembly store.");
        using var image = File.OpenRead(Path.Combine(output, composite));
        using var pe = new PEReader(image);
        var directory = pe.PEHeaders.CorHeader?.ManagedNativeHeaderDirectory ?? throw new InvalidDataException();
        Require(directory.Size >= 12 &&
            pe.GetSectionData(directory.RelativeVirtualAddress).GetReader().ReadUInt32() == 0x00525452,
            "Missing ReadyToRun image signature.");

        int before = Methods(framework);
        int linked = Methods(Path.Combine(intermediate, "linked", core));
        int packaged = Methods(Path.Combine(output, core));
        Require(linked > 0 && linked < before && linked == packaged,
            "Unable to verify trimming against the original runtime.");
        using var input = File.OpenRead(package);
        var result = new
        {
            sha256 = Convert.ToHexStringLower(SHA256.HashData(input)), abi, profile, originVerified = true,
            storeSha256 = Convert.ToHexStringLower(SHA256.HashData(elf)),
            assemblies = names.Count, uncompressedBytes = expanded, readyToRunBytes = image.Length,
            coreLibraryMethods = new { before, linked, packaged }
        };
        File.WriteAllText(report, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS {abi} CoreCLR, {names.Count} post-link images, ReadyToRun composite, core methods {before} -> {packaged}.");

        static int Methods(string file)
        {
            using var stream = File.OpenRead(file);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            Require(reader.GetString(reader.GetAssemblyDefinition().Name) == "System.Private.CoreLib",
                "Unexpected reference assembly.");
            return reader.MethodDefinitions.Count;
        }
    }

    // Read the exact deployed metadata without loading code from the package or disclosing an invalid origin.
    private static string VerifyClientProfile(byte[] image)
    {
        using var stream = new MemoryStream(image, writable: false);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
        var definition = reader.GetAssemblyDefinition();
        Require(reader.GetString(definition.Name) == "InfiniteGPU.Mobile", "Unexpected client identity.");
        foreach (var handle in definition.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(handle);
            if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)parent);
            if (!reader.StringComparer.Equals(type.Namespace, "System.Reflection") ||
                !reader.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute")) continue;
            var data = reader.GetBlobReader(attr.Value);
            Require(data.ReadUInt16() == 1, "Invalid client metadata prologue.");
            var key = data.ReadSerializedString();
            if (key is not ("MobileProfile" or "MobileApiOrigin")) continue;
            Require(fields.TryAdd(key, data.ReadSerializedString()) && data.ReadUInt16() == 0 && data.RemainingBytes == 0,
                "Duplicate or malformed client configuration.");
        }
        var profile = fields["MobileProfile"] ?? throw new InvalidDataException("Missing client profile.");
        _ = ClientEndpoint.Resolve(profile, fields.GetValueOrDefault("MobileApiOrigin"));
        return profile;
    }
}
