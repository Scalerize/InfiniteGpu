using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Desktop.Services.Updates;
using InfiniteGPU.Installer.Domain;

namespace InfiniteGPU.Desktop.Services;

internal static class InstallerAttribution
{
    private const uint Machine = 4;

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiSourceListGetInfoW(string product, IntPtr sid, uint context, uint options,
        string property, StringBuilder value, ref uint length);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoExW(string product, IntPtr sid, uint context,
        string property, StringBuilder value, ref uint length);

    internal static Uri? FirstLaunch(string appFolder, Uri frontend)
    {
        if (!string.Equals(Environment.ProcessPath, UpdateHandoff.DesktopPath, StringComparison.OrdinalIgnoreCase) ||
            typeof(InstallerAttribution).Assembly.GetName().Version is not { } version) return null;
        return Take(appFolder, frontend, version, ReadPackageName);
    }

    internal static Uri? Take(string appFolder, Uri frontend, Version version, Func<Version, string?> read)
    {
        try
        {
            if (!Path.IsPathFullyQualified(appFolder) || frontend.Scheme != Uri.UriSchemeHttps) return null;
            Directory.CreateDirectory(appFolder);
            // Claim this launch atomically. Never keep a local copy of the name, code or source.
            var marker = Path.Combine(appFolder, $"install-{version}.checked");
            if (File.Exists(marker)) return null;
            File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
            if (Code(read(version), version) is not { } code) return null;
            return new UriBuilder(frontend) { Path = "/auth/register", Query = "", Fragment = code }.Uri;
        }
        catch (Exception)
        {
            // Installer metadata is optional. Do not log paths or interrupt a normal launch.
            return null;
        }
    }

    private static string? ReadPackageName(Version version)
    {
        string product = Product.StableCode("Product", version.ToString(3));
        var buffer = new StringBuilder(1024);
        uint length = (uint)buffer.Capacity;
        if (MsiSourceListGetInfoW(product, IntPtr.Zero, Machine, 0, "PackageName", buffer, ref length) != 0)
            return null;
        var name = buffer.ToString();
        if (Code(name, version) == null) return null;

        // A machine-wide install is visible to other users. Only accept this user's own source.
        length = (uint)buffer.Capacity;
        if (MsiSourceListGetInfoW(product, IntPtr.Zero, Machine, 0, "LastUsedSource", buffer, ref length) != 0 ||
            !InProfile(buffer.ToString(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))) return null;

        // The executable can retain its original build timestamp. Windows creates its local MSI
        // cache entry at install time. Do not open the original download, which may have moved.
        length = (uint)buffer.Capacity;
        if (MsiGetProductInfoExW(product, IntPtr.Zero, Machine, "LocalPackage", buffer, ref length) != 0) return null;
        var cache = buffer.ToString();
        var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");
        if (!string.Equals(Path.GetDirectoryName(cache), installer, StringComparison.OrdinalIgnoreCase) ||
            !cache.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) return null;
        return Fresh(File.GetCreationTimeUtc(cache), DateTime.UtcNow) ? name : null;
    }

    internal static bool Fresh(DateTime installedUtc, DateTime now) =>
        installedUtc <= now && installedUtc > now.AddHours(-24);

    internal static bool InProfile(string source, string profile) =>
        Path.IsPathFullyQualified(profile) && Path.IsPathFullyQualified(source) &&
        Path.GetFullPath(source).StartsWith(Path.TrimEndingDirectorySeparator(profile) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static string? Code(string? name, Version version)
    {
        var prefix = $"InfiniteGPU.Desktop-{version.ToString(4)}-x64-";
        if (name == null || !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !name.EndsWith(".msi", StringComparison.Ordinal) || name.Length < prefix.Length + 36) return null;
        var code = name.AsSpan(prefix.Length, 32);
        if (code.IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0) return null;
        var suffix = name.AsSpan((prefix.Length + 32)..^4);
        if (!suffix.IsEmpty && (suffix.Length is < 4 or > 12 || !suffix.StartsWith(" (") ||
            suffix[^1] != ')' || suffix[2] == '0' || suffix[2..^1].IndexOfAnyExceptInRange('0', '9') >= 0))
            return null;
        return code.ToString();
    }
}
