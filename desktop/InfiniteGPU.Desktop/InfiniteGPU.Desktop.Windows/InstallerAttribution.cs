using System;
using System.IO;
using System.Management;
using Microsoft.Win32;

namespace InfiniteGPU.Desktop.Services;

internal static class InstallerAttribution
{
    private const string AttributionKey = @"Software\Scalerize\InfiniteGPU\Setup";

    // Velopack runs the install hook as a child of Setup. Retain only the consented
    // campaign for the current Windows session, until the first normal launch.
    internal static void CaptureSetup(Version version)
    {
        try
        {
            using var self = new ManagementObject($"Win32_Process.Handle='{Environment.ProcessId}'");
            using var parent = System.Diagnostics.Process.GetProcessById(checked((int)(uint)self["ParentProcessId"]));
            var source = parent.MainModule?.FileName;
            if (source == null || !InProfile(source, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ||
                Code(Path.GetFileName(source), version) is not { } code) return;
            using var key = Registry.CurrentUser.CreateSubKey(AttributionKey, true, RegistryOptions.Volatile);
            key.SetValue(version.ToString(), $"{DateTime.UtcNow.Ticks}/{code}");
        }
        catch (Exception) { /* Attribution is optional. */ }
    }

    internal static Uri? FirstLaunch(string appFolder, Uri frontend)
    {
        if (typeof(InstallerAttribution).Assembly.GetName().Version is not { } version) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AttributionKey, true);
            if (key?.GetValue(version.ToString()) is not string value) return null;
            key.DeleteValue(version.ToString(), false);
            if (value.Split('/') is not [var timestamp, var code] || !long.TryParse(timestamp, out var ticks) ||
                !Fresh(new DateTime(ticks, DateTimeKind.Utc), DateTime.UtcNow)) return null;
            return Take(appFolder, frontend, version, v => $"InfiniteGPU.Desktop-{v}-x64-{code}.exe");
        }
        catch (Exception) { return null; }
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
            !name.EndsWith(".exe", StringComparison.Ordinal) || name.Length < prefix.Length + 36) return null;
        var code = name.AsSpan(prefix.Length, 32);
        if (code.IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0) return null;
        var suffix = name.AsSpan((prefix.Length + 32)..^4);
        if (!suffix.IsEmpty && (suffix.Length is < 4 or > 12 || !suffix.StartsWith(" (") ||
            suffix[^1] != ')' || suffix[2] == '0' || suffix[2..^1].IndexOfAnyExceptInRange('0', '9') >= 0))
            return null;
        return code.ToString();
    }
}
