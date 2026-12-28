using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace InfiniteGPU.Installer.Domain;

internal static class Product
{
    public const string Name = "InfiniteGpu";
    public const string Manufacturer = "Scalerize";
    public const string UpgradeCode = "{12345678-1234-1234-1234-123456789012}";
    public const string Executable = "InfiniteGPU.Desktop.exe";
    public const string Icon = @"Assets\logo-blue.ico";
    public const string ProtocolCode = "{12345678-1234-1234-1234-123456789015}";
    public const string Locale = "1033";
    public const string Manifest = "release.json";
    public const string InstallFolder = "INSTALLFOLDER";
    public const string Feature = "ProductFeature";
    public const string IconId = "ProductIcon.exe";

    public static void ValidateVersion(Version current, Version? previous = null)
    {
        // Windows Installer compares only the first three fields, even for four-field file versions.
        if (current.Major is < 2 or > 255 || current.Minor > 255 || current.Build is < 0 or > 65535 ||
            current.Revision is < 0 or > 65535)
            throw new InvalidDataException($"Unsupported MSI version {current}.");
        if (previous != null && Compare(current, previous) <= 0)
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
