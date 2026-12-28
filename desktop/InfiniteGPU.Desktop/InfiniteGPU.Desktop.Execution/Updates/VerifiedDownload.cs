using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services.Updates;

internal interface IAttachmentPolicy
{
    Task SaveAsync(string path, Uri origin);
    Task OpenInstallerAsync(string path, Uri origin, nint owner);
}

internal sealed record SavedDownload(string Path, Uri Source, long Size, byte[] Sha256)
{
    internal async Task<FileStream> LockVerifiedAsync(CancellationToken ct)
    {
        if ((File.GetAttributes(Path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A download cannot be a symbolic link.");
        var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (file.Length != Size) throw new InvalidDataException("The saved file has changed.");
            var actual = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(Sha256, actual))
                throw new CryptographicException("The saved file has changed.");
            return file;
        }
        catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
    }
}

internal static class VerifiedDownload
{
    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(20), PooledConnectionLifetime = TimeSpan.FromMinutes(3),
        MaxConnectionsPerServer = 4
    }) { Timeout = TimeSpan.FromSeconds(60) };

    internal static async Task<SavedDownload> SaveAsync(HttpClient client, IAttachmentPolicy policy, Uri source, string destination,
        long limit, long? expected, byte[]? sha256, Action<long, long?> progress, CancellationToken ct)
    {
        if (source.Scheme != Uri.UriSchemeHttps || !source.IsDefaultPort || source.UserInfo.Length != 0 ||
            source.Fragment.Length != 0 || !Path.IsPathFullyQualified(destination) || limit < 1 ||
            expected is < 1 || expected > limit || sha256 is { Length: not 32 })
            throw new InvalidDataException("Invalid download parameters.");
        var directory = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(directory) || File.Exists(destination) ||
            File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Choose a new file in a local folder.");

        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var length = response.Content.Headers.ContentLength;
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri != source ||
            response.Content.Headers.ContentEncoding.Count != 0 || length < 0 || length > limit ||
            expected != null && length != null && expected != length)
            throw new InvalidDataException("Unexpected file response.");
        expected ??= length;
        var partial = Path.Combine(directory, $".InfiniteGPU-{Guid.NewGuid():N}.partial");
        bool ownsPartial = false, ownsFinal = false;
        try
        {
            long received = 0;
            byte[] digest;
            await using (var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                ownsPartial = true;
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    long last = Stopwatch.GetTimestamp();
                    int read;
                    while ((read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
                    {
                        received = checked(received + read);
                        if (received > limit || received > expected) throw new InvalidDataException("File exceeds its declared size.");
                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        if (Stopwatch.GetElapsedTime(last).TotalMilliseconds < 200) continue;
                        progress(received, expected);
                        last = Stopwatch.GetTimestamp();
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
                if (expected is long total && total != received) throw new EndOfStreamException("Truncated download.");
                digest = hash.GetHashAndReset();
                if (sha256 != null && !CryptographicOperations.FixedTimeEquals(sha256, digest))
                    throw new CryptographicException("The package does not match the manifest.");
                await file.FlushAsync(ct).ConfigureAwait(false);
            }
            progress(received, expected ?? received);
            ct.ThrowIfCancellationRequested();
            File.Move(partial, destination, overwrite: false);
            ownsPartial = false;
            ownsFinal = true;
            var saved = new SavedDownload(destination, new Uri(source.GetLeftPart(UriPartial.Path)), received, digest);
            await policy.SaveAsync(destination, saved.Source).ConfigureAwait(false);
            await using var validation = await saved.LockVerifiedAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            ownsFinal = false;
            return saved;
        }
        finally
        {
            if (ownsPartial) DeleteOwnFile(partial);
            if (ownsFinal) DeleteOwnFile(destination);
        }
    }

    private static void DeleteOwnFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
