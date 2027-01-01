using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Desktop.Services.Updates;

internal sealed record ReleaseManifest(string Version, string FileName, long Size, string Sha256)
{
    internal const int MaxManifestBytes = 4096;
    internal const int SignatureBytes = 64;
    internal static readonly Uri Feed = new("https://www.infinite-gpu.scalerize.fr/releases/stable/");
    [JsonIgnore] internal Uri PackageUri => new(Feed, FileName);
    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 3
    };

    internal static byte[] EmbeddedKey()
    {
        using var resource = typeof(ReleaseManifest).Assembly.GetManifestResourceStream("InfiniteGPU.ReleasePublicKey")
            ?? throw new InvalidDataException("This build has no release verification key.");
        using var reader = new StreamReader(resource);
        return Convert.FromBase64String(reader.ReadToEnd());
    }

    internal static ReleaseManifest Verify(ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> publicKey, Version installed) =>
        Check(content, signature, publicKey, installed) ?? throw new InvalidDataException("No newer Windows package.");

    internal static ReleaseManifest? Check(ReadOnlySpan<byte> content, ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> publicKey, Version installed)
    {
        if (content.Length is < 1 or > MaxManifestBytes || signature.Length != SignatureBytes)
            throw new InvalidDataException("Invalid release metadata length.");
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey, out int used);
        if (used != publicKey.Length || key.KeySize != 256 || !key.VerifyData(content, signature,
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Invalid release signature.");
        var metadata = JsonSerializer.Deserialize(content, ManifestJson.ReleaseManifest);
        if (metadata is null || !System.Version.TryParse(metadata.Version, out var version) ||
            version.Revision is < 0 or > 65535 || version.Build is < 0 or > 65535 ||
            version.Major > 255 || version.Minor > 255 || version.ToString(4) != metadata.Version ||
#if LEGACY_MSI_TEST
            metadata.FileName != $"InfiniteGPU.Desktop-{metadata.Version}-x64.msi" ||
#else
            metadata.FileName != $"InfiniteGPU.Windows-{version.ToString(3)}-full.nupkg" ||
#endif
            metadata.Size is < 1 or > int.MaxValue || metadata.Sha256 is not { Length: 64 } ||
            metadata.Sha256.AsSpan().ContainsAnyExcept("0123456789abcdef"))
            throw new InvalidDataException("Invalid release metadata.");
        var target = new Version(version.Major, version.Minor, version.Build);
        var current = new Version(installed.Major, installed.Minor, Math.Max(0, installed.Build));
        // Velopack uses the three-component release version. Changing the fourth is not an upgrade.
        return target > current ? metadata : null;
    }

    private static readonly ReleaseJsonContext ManifestJson = new(Strict);
}

[JsonSerializable(typeof(ReleaseManifest))]
internal partial class ReleaseJsonContext : JsonSerializerContext;
