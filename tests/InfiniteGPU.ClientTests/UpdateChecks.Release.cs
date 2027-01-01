using System.Diagnostics;
using System.Net;
using InfiniteGPU.Desktop.Services.Updates;

internal static partial class UpdateChecks
{
    // Use the real embedded public key, signatures, manifest and package.
    // The local handler cannot access a network and the policy cannot launch an installer.
    internal static async Task SignedReleaseAsync(string folder, Version installed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = limit.Token;
        var root = Path.GetFullPath(folder);
        var key = ReleaseManifest.EmbeddedKey();
        const string descriptor = "windows.json";
        byte[] manifest = await File.ReadAllBytesAsync(Path.Combine(root, descriptor), ct);
        byte[] signature = await File.ReadAllBytesAsync(Path.Combine(root, descriptor + ".sig"), ct);
        var expected = ReleaseManifest.Verify(manifest, signature, key, installed);
        using var feed = new HttpClient(new SignedFiles(root, expected, descriptor));
        var handoff = new Attachment();
        var policy = new WindowsAttachment();
        var destination = Directory.CreateTempSubdirectory("InfiniteGPU-Release-");
        try
        {
            var client = new UpdateClient(feed, policy, installed, destination.FullName, key, handoff.ApplyAsync);
            long last = -1;
            var package = await client.FetchAsync((received, total, version) =>
            {
                Require(total == expected.Size && received >= last && received <= total && version == expected.Version,
                    "Unexpected release progress.");
                last = received;
            }, ct) ?? throw new InvalidDataException("A verified upgrade was not offered.");
            Require(last == expected.Size && package.Manifest == expected, "The complete signed release was not saved.");
            var zone = await File.ReadAllTextAsync(package.File.Path + ":Zone.Identifier", ct);
            Require(zone.Contains("ZoneId=3"), "Windows did not mark the downloaded package.");
            var timer = Stopwatch.StartNew();
            await using (var file = await package.File.LockVerifiedAsync(ct))
                Require(file.Length == expected.Size, "Saved installation package size changed.");
            timer.Stop();
            Require(timer.Elapsed < TimeSpan.FromMinutes(1), "Package verification exceeded the updater handoff budget.");
            var warm = await client.FetchAsync(NoDownload, ct);
            Require(warm?.File.Path == package.File.Path, "The signed release was not reused.");
            var updated = new UpdateClient(feed, policy, Version.Parse(expected.Version), destination.FullName, key, handoff.ApplyAsync);
            Require(await updated.FetchAsync(NoDownload, ct) == null, "The current release was offered again.");
            Require(handoff.Opened == 0, "A release check attempted to start an installer.");
            Console.WriteLine($"PASS signed release {installed} -> {expected.Version}, {last} bytes, " +
                $"lock and verify {timer.ElapsedMilliseconds} ms, Internet zone verified, cache reused, no installation.");

            static void NoDownload(long _, long total, string version) =>
                throw new InvalidDataException($"Redundant update transfer of {total} bytes for {version}.");
        }
        finally { destination.Delete(recursive: true); }
    }

    private sealed class SignedFiles(string folder, ReleaseManifest manifest, string descriptor) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string[] names = [descriptor, descriptor + ".sig", manifest.FileName];
            string name = names.Single(name => new Uri(ReleaseManifest.Feed, name) == request.RequestUri);
            Require(request.Method == HttpMethod.Get, "Unexpected release feed mutation.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(File.OpenRead(Path.Combine(folder, name)))
            });
        }
    }
}
