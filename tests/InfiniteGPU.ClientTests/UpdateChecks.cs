using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Desktop.Services.Updates;

internal static class UpdateChecks
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static async Task RejectAsync(Func<Task> work)
    {
        try { await work(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or CryptographicException or JsonException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Accepted unsafe content.");
    }

    internal static async Task RunAsync(bool attachment)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = lifetime.Token;
        var directory = Directory.CreateTempSubdirectory("InfiniteGPU-Updater-");
        try
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var fixture = new Fixture(key);
            using var http = new HttpClient(fixture);
            var policy = new Attachment();
            var installed = new Version(1, 0, 16, 0);
            var spki = key.ExportSubjectPublicKeyInfo();
            var embedded = ReleaseManifest.EmbeddedKey();
            var package = fixture.Description;
            var manager = new UpdateClient(http, policy, installed, directory.FullName, spki);
            Require(embedded.Length > 0 && !embedded.SequenceEqual(spki), "Release public key not embedded.");
            byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var original = fixture.Manifest;
            var signature = Sign(original);
            await RejectAsync(() => Task.FromResult(ReleaseManifest.Verify(original, signature, embedded, installed)));
            foreach (var invalid in new[]
            {
                original.Concat(new byte[] { 32 }).ToArray(),
                JsonSerializer.SerializeToUtf8Bytes(package with { FileName = "../evil.msi" }, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToUtf8Bytes(package with { FileName = "https://example.invalid/x.msi" }, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToUtf8Bytes(package with { Size = -1 }, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToUtf8Bytes(package with { Size = 2147483648 }, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToUtf8Bytes(package with { Sha256 = new string('z', 64) }, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToUtf8Bytes(package with { Version = "1.0.16.2", FileName = "InfiniteGPU.Desktop-1.0.16.2-x64.msi" }, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToUtf8Bytes(package with { Version = "1.0.15.0", FileName = "InfiniteGPU.Desktop-1.0.15.0-x64.msi" }, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToUtf8Bytes(package with { Version = "01.3.2.0", FileName = "InfiniteGPU.Desktop-01.3.2.0-x64.msi" }, JsonSerializerOptions.Web),
                Encoding.UTF8.GetBytes("{\"size\":42," + Encoding.UTF8.GetString(original)[1..]),
                Encoding.UTF8.GetBytes("{\"command\":\"malformed\"," + Encoding.UTF8.GetString(original)[1..]),
                new byte[4097]
            })
            {
                var proof = invalid.Length == original.Length + 1 ? signature : Sign(invalid);
                await RejectAsync(() => Task.FromResult(ReleaseManifest.Verify(invalid, proof, spki, installed)));
            }
            Console.WriteLine("PASS manifest signature, pinned publisher, version monotonicity, strict schema and file limits.");
            await CheckCurrentAsync(http, policy, fixture, directory, spki, ct);
            await CheckHandoffAsync(directory, original, signature, package, ct);

            foreach (var issue in new[] { "bad-signature", "redirect", "offset", "truncated", "corrupt", "policy", "alter" })
            {
                fixture.Issue = issue;
                policy.Issue = issue;
                await RejectAsync(() => manager.FetchAsync((_, _, _) => { }, ct));
                Require(!directory.EnumerateFiles().Any(), "Left partial content or an unsafe package.");
            }
            Require(policy.Opened == 0, "Installer started without explicit user consent.");
            Console.WriteLine("PASS redirect, HTTP range, length, digest, Windows refusal and post-scan mutation rejection.");

            fixture.Issue = policy.Issue = "";
            var received = new List<UpdateState>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var updates = new UpdateSession(manager, state =>
            {
                received.Add(state);
                if (state.Phase == "ready") ready.TrySetResult();
                if (state.Phase == "idle") canceled.TrySetResult();
            });
            fixture.Issue = "wait";
            updates.Start();
            await fixture.Waiting.Task.WaitAsync(ct);
            var waiting = updates.State;
            Require(updates.Start() == waiting && waiting.Phase == "downloading", "Concurrent startup.");
            updates.Cancel();
            await canceled.Task.WaitAsync(ct);
            Require(updates.Start(automatic: true).Phase == "idle", "An automatic check ignored cancellation.");
            Require(received.Any(s => s.Phase == "downloading" && s.Version == package.Version), "Missing signed version in progress.");
            Require(!directory.EnumerateFiles().Any(), "Canceled download left a file.");
            int before = fixture.Packages;
            fixture.Issue = "";
            Parallel.For(0, 12, _ => updates.Start());
            await ready.Task.WaitAsync(ct);
            Require(fixture.Packages == before + 1 && updates.State is { Phase: "ready", Version: "1.1.0.0" },
                "Duplicate fetch or missing ready state.");
            var cached = await manager.FetchAsync((_, _, _) => { }, ct) ?? throw new InvalidOperationException();
            Require(fixture.Packages == before + 1 && directory.GetFiles().Length == 1, "Failed package reuse.");
            Require(received.Select(s => s.Sequence).SequenceEqual(received.Select(s => s.Sequence).Distinct().Order()),
                "Out-of-order state changes.");
            Require(received.Any(s => s.Phase == "verifying" && s.Received == package.Size), "Missing validation status.");
            static Task<bool> No() => Task.FromResult(false);
            static Task<bool> Yes() => Task.FromResult(true);
            await updates.OpenAsync(1, _ => No(), Yes, ct);
            var busy = await updates.OpenAsync(1, _ => Yes(), No, ct);
            Require(policy.Opened == 0 && busy.Error == "busy", "Consent or active job guard.");
            await File.WriteAllBytesAsync(cached.File.Path, new byte[package.Size], ct);
            var refused = await updates.OpenAsync(1, _ => Yes(), Yes, ct);
            Require(refused.Phase == "error" && policy.Opened == 0, "File was changed before launch.");
            var fresh = await manager.FetchAsync((_, _, _) => { }, ct) ?? throw new InvalidOperationException();
            Require(fresh.File.Path != cached.File.Path, "Modified file overwritten.");
            await RejectAsync(() => manager.OpenAsync(fresh with { Metadata = [0] }, 1, Yes, ct));
            await RejectAsync(() => manager.OpenAsync(fresh with { Signature = new byte[64] }, 1, Yes, ct));
            Require(policy.Opened == 0, "Invalid handoff reached Windows.");
            await manager.OpenAsync(fresh, 1, Yes, ct);
            Require(policy.Opened == 1, "Verified package not handed to mock policy.");
            Console.WriteLine("PASS cancellation, retry, single flight, cache, job guard and launch-time tamper check. No MSI executed.");
            await CheckRestartAsync(http, policy, installed, directory, spki, ct);

            if (attachment)
            {
                var text = Path.Combine(directory.FullName, "test.txt");
                await File.WriteAllTextAsync(text, "This inert file tests Windows attachment security.", ct);
                await new WindowsAttachment().SaveAsync(text, new Uri("https://example.org/test.txt?sig=excluded"));
                var zone = await File.ReadAllTextAsync(text + ":Zone.Identifier", ct);
                Require(zone.Contains("ZoneId=3") && !zone.Contains("excluded"), "Internet zone metadata.");
                Console.WriteLine("PASS Windows Attachment Manager applied Internet zone metadata without the signed query.");
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task CheckCurrentAsync(HttpClient http, Attachment policy, Fixture fixture,
        DirectoryInfo directory, byte[] key, CancellationToken ct)
    {
        foreach (var version in new[] { Version.Parse(fixture.Description.Version), new Version(1, 2, 0, 0) })
        {
            var client = new UpdateClient(http, policy, version, directory.FullName, key);
            var completion = new TaskCompletionSource<UpdateState>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var updates = new UpdateSession(client, status => completion.TrySetResult(status));
            updates.Start(automatic: true);
            var status = await completion.Task.WaitAsync(ct);
            Require(status is { Phase: "idle", Error: null } && fixture.Packages == 0, "Reinstall or downgrade offered.");
        }
        Console.WriteLine("PASS silent background checks for current and ahead-of-feed installations.");
    }

    private static async Task CheckHandoffAsync(DirectoryInfo directory, byte[] metadata, byte[] signature,
        ReleaseManifest release, CancellationToken ct)
    {
        var request = new UpdateHandoff(123, 12345678, Guid.Empty, metadata, signature);
        using var buffer = new MemoryStream();
        request.Write(buffer);
        buffer.Position = 0;
        var decoded = UpdateHandoff.Read(buffer);
        Require(decoded.ParentId == 123 && decoded.StartedUtc == request.StartedUtc && decoded.Slot == request.Slot &&
            decoded.Metadata.SequenceEqual(metadata) && decoded.Signature.SequenceEqual(signature) &&
            decoded.PackagePath(directory.FullName, release) == Path.Combine(directory.FullName, release.FileName),
            "The helper received an invalid request.");
        foreach (var invalid in new[] { request with { Metadata = new byte[4097] },
                     request with { Signature = [1] }, request with { ParentId = -1 } })
        {
            using var broken = new MemoryStream();
            invalid.Write(broken);
            broken.Position = 0;
            await RejectAsync(() => Task.FromResult(UpdateHandoff.Read(broken)));
        }
        var work = directory.CreateSubdirectory("restart-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(work.FullName, "keep.txt");
        var output = Path.Combine(work.FullName, UpdateHandoff.Helper);
        await File.WriteAllBytesAsync(source, metadata, ct);
        await using (var staged = await UpdateLauncher.StageAsync(source, output, ct))
        {
            await RejectAsync(() => File.WriteAllBytesAsync(output, signature, ct));
            Require(staged.Length == metadata.Length, "Staging changed the helper size.");
        }
        var other = directory.CreateSubdirectory("restart-keep");
        var unrelated = Path.Combine(other.FullName, UpdateHandoff.Helper);
        await File.WriteAllBytesAsync(unrelated, signature, ct);
        UpdateLauncher.Clean(directory.FullName);
        Require(!File.Exists(output) && File.Exists(source) && File.Exists(unrelated), "Unsafe cleanup.");
        work.Delete(recursive: true);
        other.Delete(recursive: true);
        Console.WriteLine("PASS bounded handoff, locked temporary copy and scoped cleanup.");
    }

    private static async Task CheckRestartAsync(HttpClient http, Attachment policy, Version installed,
        DirectoryInfo directory, byte[] key, CancellationToken ct)
    {
        int started = 0;
        var client = new UpdateClient(http, policy, installed, directory.FullName, key, async (package, pause, token) =>
        {
            await RejectAsync(() => File.WriteAllBytesAsync(package.File.Path, [42], token));
            if (!await pause()) return false;
            started++;
            return true;
        });
        var ready = new TaskCompletionSource<UpdateState>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var updates = new UpdateSession(client, s =>
        {
            if (s.Phase == "ready") ready.TrySetResult(s);
        }, previousFailure: true);
        updates.Start(automatic: true);
        Require((await ready.Task.WaitAsync(ct)).Error == "install", "Rollback not surfaced.");
        var busy = await updates.OpenAsync(1, _ => Task.FromResult(true), () => Task.FromResult(false), ct);
        Require(busy.Error == "busy" && started == 0, "Restart interrupted a running job.");
        var opening = await updates.OpenAsync(1, _ => Task.FromResult(true), () => Task.FromResult(true), ct);
        await updates.OpenAsync(1, _ => Task.FromResult(true), () => Task.FromResult(true), ct);
        Require(opening.Phase == "opened" && started == 1 && policy.Opened == 1, "Duplicate installer or unsafe fallback.");
        Console.WriteLine("PASS failure recovery, busy refusal, locked package and exactly one restart handoff.");
    }

    private sealed class Attachment : IAttachmentPolicy
    {
        public string Issue = "";
        public int Opened;
        public Task SaveAsync(string path, Uri origin)
        {
            if (Issue == "policy") throw new UnauthorizedAccessException();
            if (Issue == "alter") File.AppendAllText(path, "changed");
            return Task.CompletedTask;
        }

        public Task OpenInstallerAsync(string path, Uri origin, nint owner)
        {
            Opened++;
            return Task.CompletedTask;
        }
    }

    private sealed class Fixture(ECDsa key) : HttpMessageHandler
    {
        private readonly byte[] _payload = RandomNumberGenerator.GetBytes(260_111);
        public string Issue = "";
        public int Packages;
        public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReleaseManifest Description => new("1.1.0.0", "InfiniteGPU.Desktop-1.1.0.0-x64.msi",
            _payload.Length, Convert.ToHexStringLower(SHA256.HashData(_payload)));
        public byte[] Manifest => JsonSerializer.SerializeToUtf8Bytes(Description, JsonSerializerOptions.Web);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uri uri = request.RequestUri!;
            Require(request.Method == HttpMethod.Get && request.Headers.Authorization == null &&
                uri.AbsoluteUri.StartsWith(ReleaseManifest.Feed.AbsoluteUri, StringComparison.Ordinal), "Invalid feed URL or leaked credentials.");
            byte[] bytes;
            HttpStatusCode code = HttpStatusCode.OK;
            if (uri.AbsolutePath.EndsWith("/release.json")) bytes = Manifest;
            else if (uri.AbsolutePath.EndsWith("/release.json.sig"))
            {
                bytes = key.SignData(Manifest, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
                if (Issue == "bad-signature") bytes[0] ^= 1;
            }
            else
            {
                Require(uri == Description.PackageUri, "Unexpected file name.");
                Interlocked.Increment(ref Packages);
                if (Issue == "wait")
                {
                    Waiting.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                bytes = _payload.ToArray();
                if (Issue == "redirect") code = HttpStatusCode.TemporaryRedirect;
                if (Issue == "offset") code = HttpStatusCode.PartialContent;
                if (Issue == "truncated") bytes = bytes[..^1];
                if (Issue == "corrupt") bytes[999] ^= 1;
            }
            return new HttpResponseMessage(code) { Content = new ByteArrayContent(bytes), RequestMessage = request };
        }
    }
}
