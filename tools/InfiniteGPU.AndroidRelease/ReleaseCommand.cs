using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.AndroidRelease;

internal sealed class ReleaseFailure(string message) : Exception(message);

internal sealed record ReleaseSettings(int ToolTimeoutSeconds, int DownloadTimeoutSeconds, int MaxToolOutputChars)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static ReleaseSettings Load()
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        var config = JsonSerializer.Deserialize<ReleaseSettings>(file, Json);
        return config is { ToolTimeoutSeconds: > 0 and <= 3600, DownloadTimeoutSeconds: > 0 and <= 3600,
            MaxToolOutputChars: >= 1024 and <= 16777216 } ? config :
            throw new ReleaseFailure("Invalid Android release settings.");
    }
}

internal sealed record SignedPackage(string Apk, string VersionName, int VersionCode, int PreviousVersionCode,
    string CertificateSha256, string BuildTools);

internal sealed record ReleaseCommand(string Root, Version Version, SignedPackage? Prepare, Uri? Origin, bool IncludeManifest)
{
    internal const int MaximumCode = 2_100_000_000;

    internal static Version ParseVersion(string value)
    {
        if (!System.Version.TryParse(value, out var version) || version.Revision < 0 ||
            version.Major > ushort.MaxValue || version.Minor > ushort.MaxValue ||
            version.Build > ushort.MaxValue || version.Revision > ushort.MaxValue ||
            value != version.ToString(4))
            throw new ReleaseFailure("Expected a four-part release version.");
        return version;
    }

    internal static ReleaseCommand Parse(string[] args)
    {
        if (args.Length % 2 == 0) throw new ReleaseFailure("Missing command or option value.");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i += 2)
            if (!options.TryAdd(args[i], args[i + 1]) || string.IsNullOrWhiteSpace(args[i + 1]))
                throw new ReleaseFailure("Duplicate or empty option.");
        string Take(string name) => options.Remove(name, out var value) ? value :
            throw new ReleaseFailure($"Required option {name} is missing.");
        int Code(string name) => int.TryParse(Take(name), NumberStyles.None, CultureInfo.InvariantCulture, out var code) &&
            code <= MaximumCode ? code : throw new ReleaseFailure("Invalid version code.");
        var root = Path.GetFullPath(Take("--root"));
        var version = ParseVersion(Take("--version"));
        ReleaseCommand command;
        if (args[0] == "prepare")
        {
            var input = new SignedPackage(Path.GetFullPath(Take("--apk")), Take("--version-name"),
                Code("--version-code"), Code("--previous-version-code"),
                Certificate(Take("--certificate-sha256")), Path.GetFullPath(Take("--build-tools")));
            if (input.VersionName != version.ToString(4) &&
                !(version.Revision == 0 && input.VersionName == version.ToString(3)))
                throw new ReleaseFailure("The Android version name does not match the release version.");
            if (input.VersionCode <= input.PreviousVersionCode)
                throw new ReleaseFailure("The Android version code must increase.");
            command = new(root, version, input, null, false);
        }
        else if (args[0] is "verify-apk" or "verify-release")
        {
            var raw = Take("--origin");
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var origin) || !origin.IsWellFormedOriginalString() ||
                origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 || origin.Query.Length != 0 ||
                origin.Fragment.Length != 0 || origin.AbsolutePath != "/" || origin.IsLoopback)
                throw new ReleaseFailure("Expected a public HTTPS origin without credentials or path.");
            command = new(root, version, null, origin, args[0] == "verify-release");
        }
        else throw new ReleaseFailure("Unknown command. Use --help.");
        if (options.Count != 0) throw new ReleaseFailure("Unknown option. Use --help.");
        return command;
    }

    private static string Certificate(string input)
    {
        var digest = input.Replace(":", "", StringComparison.Ordinal);
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit))
            throw new ReleaseFailure("Expected the public app signing certificate SHA-256.");
        return digest.ToLowerInvariant();
    }
}
