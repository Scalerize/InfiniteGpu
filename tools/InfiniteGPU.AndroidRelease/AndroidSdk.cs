using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace InfiniteGPU.AndroidRelease;

internal sealed record PackageIdentity(string VersionName, int VersionCode, string CertificateSha256);

internal sealed partial class AndroidSdk(string directory, ReleaseSettings settings)
{
    // Run the SDK's own JAR directly. This avoids passing untrusted paths through the .bat shell.
    internal async Task<PackageIdentity> InspectAsync(string apk, CancellationToken ct)
    {
        var aapt = Path.Combine(directory, OperatingSystem.IsWindows() ? "aapt.exe" : "aapt");
        var signer = Path.Combine(directory, "lib", "apksigner.jar");
        if (!File.Exists(aapt) || !File.Exists(signer))
            throw new ReleaseFailure("Select the Android SDK build-tools directory containing aapt and lib/apksigner.jar.");
        var signing = await RunAsync("java", ["-Duser.language=en", "-Duser.country=US", "-jar", signer,
            "verify", "--verbose", "--print-certs", apk], ct);
        var badging = await RunAsync(aapt, ["dump", "badging", apk], ct);
        var tree = await RunAsync(aapt, ["dump", "xmltree", apk, "AndroidManifest.xml"], ct);
        return Parse(signing, badging, tree);
    }

    [GeneratedRegex(@"^package: name='com\.scalerize\.infinitegpu' versionCode='([0-9]+)' versionName='([0-9.]+)'(?: |$)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageLine();

    internal static PackageIdentity Parse(string signing, string badging, string tree)
    {
        const string prefix = "Signer #1 certificate SHA-256 digest: ";
        var lines = signing.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var fingerprints = lines.Where(s => s.StartsWith("Signer #", StringComparison.Ordinal) &&
            s.Contains(" certificate SHA-256 digest: ", StringComparison.Ordinal)).ToArray();
        if (fingerprints is not [var line] || !line.StartsWith(prefix, StringComparison.Ordinal) ||
            line.Length != prefix.Length + 64 ||
            line.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0 ||
            !lines.Contains("Number of signers: 1", StringComparer.Ordinal) ||
            !lines.Any(s => s.StartsWith("Signer #1 certificate DN: ", StringComparison.Ordinal)) ||
            signing.Contains("Android Debug", StringComparison.OrdinalIgnoreCase))
            throw new ReleaseFailure("Expected a single release app signing certificate.");

        var fields = badging.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var packages = fields.Where(s => s.StartsWith("package:", StringComparison.Ordinal)).ToArray();
        if (packages is not [var package] || package.Contains(" split=", StringComparison.Ordinal) ||
            PackageLine().Match(package) is not { Success: true } match ||
            !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ||
            code is < 1 or > ReleaseCommand.MaximumCode)
            throw new ReleaseFailure("Expected a standalone com.scalerize.infinitegpu APK with an Android version.");

        var attributes = tree.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (fields.Any(s => s.StartsWith("application-debuggable", StringComparison.Ordinal)) ||
            !attributes.Any(s => s.StartsWith("E: application ", StringComparison.Ordinal)) ||
            attributes.Any(s => (s.StartsWith("A: android:debuggable(", StringComparison.Ordinal) ||
                s.StartsWith("A: android:testOnly(", StringComparison.Ordinal)) &&
                !s.EndsWith("=(type 0x12)0x0", StringComparison.Ordinal)))
            throw new ReleaseFailure("Cannot publish a debuggable, test-only or unreadable APK.");
        return new(match.Groups[2].Value, code, line[prefix.Length..].ToLowerInvariant());
    }

    private async Task<string> RunAsync(string file, string[] arguments, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(settings.ToolTimeoutSeconds));
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "HOME", "USERPROFILE", "LANG" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        using var process = Process.Start(start) ?? throw new ReleaseFailure("Cannot start Android SDK verification.");
        try
        {
            var output = ReadAsync(process.StandardOutput, limit.Token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
            var text = await output;
            await errors;
            await process.WaitForExitAsync(limit.Token);
            if (process.ExitCode != 0)
                throw new ReleaseFailure(file == "java" ? "apksigner verification failed." : "aapt inspection failed.");
            return text;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private async Task<string> ReadAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer, ct) is > 0 and var count)
        {
            if (count > settings.MaxToolOutputChars - text.Length)
                throw new ReleaseFailure("Unexpectedly large Android SDK output.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }
}
