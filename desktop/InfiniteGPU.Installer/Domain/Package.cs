using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace InfiniteGPU.Installer.Domain;

internal static class Product
{
    public const string Name = "InfiniteGpu";
    public const string Manufacturer = "Scalerize";
    public const string UpgradeCode = "{12345678-1234-1234-1234-123456789012}";
    public const string LegacyExecutable = "Scalerize.InfiniteGpu.Desktop.exe";
    public const string Executable = "InfiniteGPU.Desktop.exe";
    public const string Icon = @"Assets\logo-blue.ico";
    public const string ProtocolCode = "{12345678-1234-1234-1234-123456789015}";
    public const string LegacyMainCode = "{12345678-1234-1234-1234-123456789013}";
    public const string Locale = "1033";
    public const string Manifest = "release.json";
    public const string InstallFolder = "INSTALLFOLDER";
    public const string Feature = "ProductFeature";
    public const string IconId = "ProductIcon.exe";

    public static readonly Version LastLegacy = new(1, 0, 16, 0);

    public static void ValidateVersion(Version current, Version previous)
    {
        // Windows Installer compares only the first three fields, even for four-field file versions.
        if (current.Major > 255 || current.Minor > 255 || current.Build is < 0 or > 65535 ||
            current.Revision is < 0 or > 65535 || Compare(current, previous) <= 0)
            throw new InvalidDataException($"MSI version {current} must advance the first three fields beyond {previous}.");
    }

    private static int Compare(Version current, Version previous) =>
        new Version(current.Major, current.Minor, current.Build)
            .CompareTo(new Version(previous.Major, previous.Minor, previous.Build));

    public static string Identifier(string kind, string path) =>
        kind + Convert.ToHexString(Hash(kind, path).AsSpan(0, 12));

    public static string StableCode(string kind, string path)
    {
        // Private v8 UUID namespace. Component identities are independent of file contents and build paths.
        byte[] bytes = Hash(kind, path);
        bytes[6] = (byte)((bytes[6] & 15) | 0x80);
        bytes[8] = (byte)((bytes[8] & 63) | 0x80);
        return new Guid(bytes.AsSpan(0, 16), bigEndian: true).ToString("B").ToUpperInvariant();
    }

    private static byte[] Hash(string kind, string path) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{UpgradeCode}/{kind}/{path.ToUpperInvariant()}"));
}

internal sealed record Payload(string Source, string Path, string Name, string Id, string Component,
    string ComponentCode, string Directory, int Size, int Sequence, string Sha256, string? Version,
    string? Language, int[]? Hash);

internal sealed record PackageFolder(string Id, string Parent, string Name);
internal sealed record Cabinet(int Number, IReadOnlyList<Payload> Files)
{
    public string Name => $"payload{Number:D4}.cab";
}

internal sealed record Package(Version Version, IReadOnlyList<PackageFolder> Folders,
    IReadOnlyList<Payload> Files, IReadOnlyList<Cabinet> Cabinets, Payload Icon)
{
    public string FileName => $"InfiniteGPU.Desktop-{Version.ToString(4)}-x64.msi";
    public string ProductCode => Product.StableCode("Product", Version.ToString(3));
}

internal sealed record Release(string Version, string FileName, long Size, string Sha256);
