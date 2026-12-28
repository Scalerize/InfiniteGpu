using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.AndroidRelease;

internal sealed record AndroidManifest(string Version, string Channel, string FileName, string Sha256, long Size);

internal static class AndroidChannel
{
    private const string Channel = "stable";
    private const string Manifest = "android.json";
    private const int MaxManifestBytes = 4096;
    private const string ApkMime = "application/vnd.android.package-archive";
    private static string FileName(Version version) => $"InfiniteGPU.Android-{version.ToString(4)}.apk";

    internal static async Task<AndroidManifest> PrepareAsync(string root, Version version, SignedPackage input,
        Func<string, CancellationToken, Task<PackageIdentity>> inspect, CancellationToken ct)
    {
        var channel = Path.Combine(root, "releases", Channel);
        var target = Path.Combine(channel, FileName(version));
        Directory.CreateDirectory(root);
        await using var exclusive = new FileStream(Path.Combine(root, ".android-release.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (File.Exists(target)) throw new ReleaseFailure("This APK already exists. Use a new release version.");
        if (input.VersionCode <= input.PreviousVersionCode || input.VersionCode > ReleaseCommand.MaximumCode ||
            input.PreviousVersionCode < 0)
            throw new ReleaseFailure("Android version code must exceed all previously released builds.");

        // Validate exactly the bytes to promote. Both scratch files stay outside releases/stable.
        var stem = Path.Combine(root, $".android-{Guid.NewGuid():N}");
        var apk = stem + ".apk";
        var json = stem + ".json";
        try
        {
            await using (var source = File.OpenRead(input.Apk))
            await using (var staged = new FileStream(apk, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await source.CopyToAsync(staged, ct);

            AndroidManifest manifest;
            await using (var stream = File.OpenRead(apk))
            {
                if (stream.Length == 0) throw new ReleaseFailure("Empty APK.");
                var identity = await inspect(apk, ct);
                if (identity.VersionCode != input.VersionCode || identity.VersionName != input.VersionName ||
                    identity.CertificateSha256 != input.CertificateSha256)
                    throw new ReleaseFailure("The APK version or app signing certificate differs from the expected release.");
                manifest = new(version.ToString(4), Channel, FileName(version),
                    Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)), stream.Length);
            }

            var current = Path.Combine(channel, Manifest);
            if (File.Exists(current))
            {
                var (previous, previousBytes) = await ReadLocalAsync(channel, ct);
                if (ReleaseCommand.ParseVersion(previous.Version) >= version)
                    throw new ReleaseFailure("The release version must increase.");
                var installed = await inspect(Path.Combine(channel, previous.FileName), ct);
                if (installed.CertificateSha256 != input.CertificateSha256 ||
                    installed.VersionCode > input.PreviousVersionCode)
                    throw new ReleaseFailure("Check the installed signing identity and previous version code.");
                var backup = Path.Combine(root, "rollback", $"android-{previous.Version}.json");
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                if (!File.Exists(backup)) await WriteNewAsync(backup, previousBytes, ct);
                else if (!(await ReadManifestBytesAsync(backup, ct)).AsSpan().SequenceEqual(previousBytes))
                    throw new ReleaseFailure("The rollback manifest already exists with different bytes.");
            }
            await WriteNewAsync(json, JsonSerializer.SerializeToUtf8Bytes(manifest, ReleaseSettings.Json), ct);
            Directory.CreateDirectory(channel);
            ct.ThrowIfCancellationRequested();
            File.Move(apk, target, overwrite: false);
            File.Move(json, current, overwrite: true);
            return manifest;
        }
        finally
        {
            File.Delete(apk);
            File.Delete(json);
        }
    }

    private static async Task WriteNewAsync(string path, byte[] bytes, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, ct);
    }

    private static async Task<byte[]> ReadManifestBytesAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxManifestBytes) throw new ReleaseFailure("Invalid local android.json size.");
        byte[] bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private static async Task<(AndroidManifest Metadata, byte[] Bytes)> ReadLocalAsync(string channel, CancellationToken ct)
    {
        var bytes = await ReadManifestBytesAsync(Path.Combine(channel, Manifest), ct);
        var manifest = JsonSerializer.Deserialize<AndroidManifest>(bytes, ReleaseSettings.Json);
        if (manifest is not { Channel: Channel, Size: > 0, Sha256.Length: 64 } ||
            manifest.FileName != FileName(ReleaseCommand.ParseVersion(manifest.Version)))
            throw new ReleaseFailure("Invalid local Android manifest.");
        await using var stream = File.OpenRead(Path.Combine(channel, manifest.FileName));
        if (stream.Length != manifest.Size || !manifest.Sha256.Equals(
            Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)), StringComparison.OrdinalIgnoreCase))
            throw new ReleaseFailure("Local APK size or digest does not match the manifest.");
        return (manifest, bytes);
    }

    internal static async Task<AndroidManifest> VerifyPublicAsync(string root, Version version, Uri origin,
        bool includeManifest, HttpClient http, CancellationToken ct)
    {
        var (manifest, bytes) = await ReadLocalAsync(Path.Combine(root, "releases", Channel), ct);
        if (manifest.Version != version.ToString(4)) throw new ReleaseFailure("Unexpected local release version.");
        await VerifyFileAsync(manifest.FileName, ApkMime, manifest.Size, Convert.FromHexString(manifest.Sha256));
        if (includeManifest) await VerifyFileAsync(Manifest, "application/json", bytes.Length, SHA256.HashData(bytes));
        return manifest;

        async Task VerifyFileAsync(string name, string mime, long size, byte[] expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/releases/{Channel}/{name}"));
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.OK ||
                !string.Equals(headers.ContentType?.MediaType, mime, StringComparison.OrdinalIgnoreCase) ||
                headers.ContentLength is { } length && length != size || headers.ContentEncoding.Count != 0)
                throw new ReleaseFailure("Unexpected HTTP status, content type, size or encoding.");

            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            byte[] buffer = new byte[81920];
            long remaining = size;
            while (await stream.ReadAsync(buffer, ct) is > 0 and var count)
            {
                if (count > remaining) throw new ReleaseFailure("Public file exceeds the expected size.");
                digest.AppendData(buffer, 0, count);
                remaining -= count;
            }
            if (remaining != 0 || !digest.GetHashAndReset().AsSpan().SequenceEqual(expected))
                throw new ReleaseFailure("Public bytes do not match the local release.");
        }
    }
}
