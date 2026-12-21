using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services.Updates;

internal sealed record ValidatedPackage(ReleaseManifest Manifest, SavedDownload File, byte[] Metadata, byte[] Signature);

internal sealed class UpdateClient(HttpClient client, IAttachmentPolicy policy, Version installed, string root, byte[] publicKey,
    Func<ValidatedPackage, Func<Task<bool>>, CancellationToken, Task<bool>>? handoff = null)
{
    internal async Task<ValidatedPackage?> FetchAsync(Action<long, long, string> notify, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var data = ReadAsync("release.json", ReleaseManifest.MaxManifestBytes, deadline.Token);
        var signature = ReadAsync("release.json.sig", ReleaseManifest.SignatureBytes, deadline.Token);
        var metadata = await Task.WhenAll(data, signature).ConfigureAwait(false);
        var release = ReleaseManifest.Check(metadata[0], metadata[1], publicKey, installed);
        if (release == null) return null;
        var directory = Directory.CreateDirectory(root);
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Invalid update folder.");
        string path = Path.Combine(directory.FullName, release.FileName);
        var digest = Convert.FromHexString(release.Sha256);
        // Prefer reusing an existing signed release. Never replace user files or run an unverified local copy.
        if (File.Exists(path))
        {
            var cached = new SavedDownload(path, release.PackageUri, release.Size, digest);
            bool intact = false;
            try
            {
                await using var validation = await cached.LockVerifiedAsync(ct).ConfigureAwait(false);
                intact = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Security.Cryptography.CryptographicException)
            {
                path = Path.Combine(Directory.CreateDirectory(Path.Combine(directory.FullName,
                    Guid.NewGuid().ToString("N"))).FullName, release.FileName);
            }
            if (intact)
            {
                await policy.SaveAsync(path, release.PackageUri).ConfigureAwait(false);
                await using var validation = await cached.LockVerifiedAsync(ct).ConfigureAwait(false);
                return new(release, cached, metadata[0], metadata[1]);
            }
        }
        notify(0, release.Size, release.Version);
        var file = await VerifiedDownload.SaveAsync(client, policy, release.PackageUri, path, int.MaxValue,
            release.Size, digest, (received, _) => notify(received, release.Size, release.Version), ct).ConfigureAwait(false);
        return new(release, file, metadata[0], metadata[1]);
    }

    private async Task<byte[]> ReadAsync(string name, int maximum, CancellationToken ct)
    {
        var source = new Uri(ReleaseManifest.Feed, name);
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != source ||
            response.Content.Headers.ContentEncoding.Count != 0 || response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("Unexpected release feed response.");
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[maximum + 1];
        int read = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: ct)
            .ConfigureAwait(false);
        if (read == 0 || read > maximum) throw new InvalidDataException("Invalid release metadata length.");
        return buffer[..read];
    }

    internal async Task<bool> OpenAsync(ValidatedPackage package, nint owner, Func<Task<bool>> pause, CancellationToken ct)
    {
        var release = ReleaseManifest.Verify(package.Metadata, package.Signature, publicKey, installed);
        var file = package.File;
        if (release != package.Manifest || file.Source != release.PackageUri || Path.GetFileName(file.Path) != release.FileName ||
            file.Size != release.Size || Convert.ToHexStringLower(file.Sha256) != release.Sha256)
            throw new InvalidDataException("Package reference mismatch.");
        // Leave the read-only handle open until the Windows shell has taken control of the request.
        await using var held = await file.LockVerifiedAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (handoff != null) return await handoff(package, pause, ct).ConfigureAwait(false);
        if (!await pause().ConfigureAwait(false)) return false;
        ct.ThrowIfCancellationRequested();
        await policy.OpenInstallerAsync(file.Path, file.Source, owner).ConfigureAwait(false);
        return true;
    }
}
