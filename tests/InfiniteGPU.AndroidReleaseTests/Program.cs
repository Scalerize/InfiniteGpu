using System.Net;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.AndroidRelease;

using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var ct = stop.Token;
var fixture = Directory.CreateTempSubdirectory("InfiniteGPU.AndroidReleaseTests-");
try
{
    var root = fixture.FullName;
    var channel = Path.Combine(root, "releases", "stable");
    var apk = Path.Combine(root, "source.apk");
    var json = Path.Combine(channel, "android.json");
    var msi = Path.Combine(channel, "release.json");
    var signature = Path.Combine(channel, "release.json.sig");
    Directory.CreateDirectory(channel);
    await File.WriteAllTextAsync(msi, "unchanged", ct);
    var desktopSignature = RandomNumberGenerator.GetBytes(64);
    await File.WriteAllBytesAsync(signature, desktopSignature, ct);
    var payload = "signed APK fixture"u8.ToArray();
    await File.WriteAllBytesAsync(apk, payload, ct);
    var sha = new string('a', 64);
    var version = new Version(2, 0, 0, 0);
    string[] command = ["prepare", "--root", root, "--version", "2.0.0.0", "--apk", apk,
        "--certificate-sha256", sha, "--version-name", "2.0.0", "--build-tools", root,
        "--previous-version-code", "41", "--version-code", "42"];
    var input = ReleaseCommand.Parse(command).Prepare!;
    Reject(() => ReleaseCommand.Parse([.. command, "--version", "1.1.1.1"]));
    Reject(() => ReleaseCommand.Parse([.. command[..^1], "41"]));
    Reject(() => ReleaseCommand.Parse([.. command[..^1], "2100000001"]));
    foreach (var bad in new[] { "2.0", "02.0.0.0", "2.0.0.65536", "2.0.0.0/../file" })
        Reject(() => ReleaseCommand.ParseVersion(bad));
    foreach (var origin in new[] { "http://example.invalid", "https://example.invalid/?test=1",
        "https://example.invalid/path", "https://localhost", "https://example.invalid/#fragment" })
        Reject(() => ReleaseCommand.Parse(["verify-apk", "--root", root, "--version", "2.0.0.0", "--origin", origin]));

    var cert = $"Number of signers: 1\nSigner #1 certificate DN: CN=Fixture\nSigner #1 certificate SHA-256 digest: {sha}";
    const string badge = "package: name='com.scalerize.infinitegpu' versionCode='42' versionName='2.0.0'";
    const string tree = "E: application (line=3)\nA: android:debuggable(0x0101000f)=(type 0x12)0x0";
    var expected = new PackageIdentity("2.0.0", 42, sha);
    Require(AndroidSdk.Parse(cert, badge, tree) == expected);
    Reject(() => AndroidSdk.Parse(cert, badge + "\napplication-debuggable", tree));
    Reject(() => AndroidSdk.Parse(cert, badge, tree.Replace("0x0", "0xffffffff")));
    Reject(() => AndroidSdk.Parse(cert, badge, tree.Replace("debuggable", "testOnly").Replace("0x0", "0xffffffff")));
    Reject(() => AndroidSdk.Parse(cert, badge + " split='config.arm64_v8a'", tree));
    Reject(() => AndroidSdk.Parse(cert, badge.Replace("com.scalerize", "com.other"), tree));
    Reject(() => AndroidSdk.Parse(cert.Replace("CN=Fixture", "CN=Android Debug"), badge, tree));
    Reject(() => AndroidSdk.Parse(cert + "\n" + cert, badge, tree));

    foreach (var mismatch in new[] { expected with { VersionName = "1.9" }, expected with { VersionCode = 43 },
        expected with { CertificateSha256 = new string('b', 64) } })
        await RejectAsync(() => AndroidChannel.PrepareAsync(root, version, input, (_, _) => Task.FromResult(mismatch), ct));
    Require(!File.Exists(json) && !Directory.EnumerateFiles(channel, "*.apk").Any());
    var release = await AndroidChannel.PrepareAsync(root, version, input, (_, _) => Task.FromResult(expected), ct);
    var apkFile = Path.Combine(channel, release.FileName);
    var previous = await File.ReadAllBytesAsync(json, ct);
    var metadata = JsonSerializer.Deserialize<AndroidManifest>(previous, ReleaseSettings.Json);
    Require(metadata == new AndroidManifest("2.0.0.0", "stable", "InfiniteGPU.Android-2.0.0.0.apk",
        Convert.ToHexStringLower(SHA256.HashData(payload)), payload.Length));
    await File.WriteAllTextAsync(apk, "changed", ct);
    await RejectAsync(() => AndroidChannel.PrepareAsync(root, version, input, (_, _) => Task.FromResult(expected), ct));
    Require((await File.ReadAllBytesAsync(apkFile, ct)).SequenceEqual(payload));

    var handler = new FakePublicFiles(payload, previous);
    using var http = new HttpClient(handler);
    Task<AndroidManifest> Verify(bool include) => AndroidChannel.VerifyPublicAsync(root, version,
        new Uri("https://example.invalid"), include, http, ct);
    Require(await Verify(false) == release && handler.Requests == 1);
    Require(await Verify(true) == release && handler.Requests == 3);
    foreach (var failure in new[] { "redirect", "mime", "size", "truncated", "apk", "manifest" })
    {
        handler.Failure = failure;
        await RejectAsync(() => Verify(true));
    }

    var next = new Version(2, 0, 1, 0);
    var signed = input with { VersionName = "2.0.1", VersionCode = 43 };
    Task<PackageIdentity> Inspect(string path, CancellationToken _) => Task.FromResult(path == apkFile ? expected :
        expected with { VersionName = "2.0.1", VersionCode = 43 });
    await RejectAsync(() => AndroidChannel.PrepareAsync(root, next, signed, Inspect, ct));
    Require((await File.ReadAllBytesAsync(json, ct)).SequenceEqual(previous));
    await AndroidChannel.PrepareAsync(root, next, signed with { PreviousVersionCode = 42 }, Inspect, ct);
    Require((await File.ReadAllBytesAsync(Path.Combine(root, "rollback", "android-2.0.0.0.json"), ct)).SequenceEqual(previous));
    Require((await File.ReadAllBytesAsync(apkFile, ct)).SequenceEqual(payload));
    Require(await File.ReadAllTextAsync(msi, ct) == "unchanged");
    Require((await File.ReadAllBytesAsync(signature, ct)).SequenceEqual(desktopSignature));
    Console.WriteLine("OK arguments, signature and package validation, version monotonicity, rollback, immutable APK and MSI, fake HTTP checks.");
    if (args is ["--sdk", var tools, var platform, .. var remaining])
    {
        channel = await SdkFixture.RunAsync(root, tools, platform, ct);
        args = remaining;
    }
    if (args is ["--landing", var frontend]) await CheckLandingAsync(frontend, channel, ct);
    else if (args.Length != 0) throw new ArgumentException("Expected [--sdk <build-tools> <android.jar>] [--landing <frontend>].");
}
finally
{
    if (fixture.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
        fixture.Name.StartsWith("InfiniteGPU.AndroidReleaseTests-", StringComparison.Ordinal))
        fixture.Delete(recursive: true);
}

static async Task CheckLandingAsync(string frontend, string channel, CancellationToken ct)
{
    var start = new ProcessStartInfo("node")
    {
        WorkingDirectory = Path.GetFullPath(frontend), UseShellExecute = false, CreateNoWindow = true,
        ArgumentList = { "tests/landing.browser.mjs", "--android-only", "--android-fixture", channel }
    };
    start.Environment.Remove("IG_SCREENSHOTS");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the landing tests.");
    try
    {
        await process.WaitForExitAsync(ct);
        Require(process.ExitCode == 0);
    }
    finally
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
    }
}

static void Require(bool expected, [CallerArgumentExpression(nameof(expected))] string? expression = null)
{
    if (!expected) throw new InvalidOperationException(expression);
}

static void Reject(Action action)
{
    try { action(); }
    catch (ReleaseFailure) { return; }
    throw new InvalidOperationException("Expected a release refusal.");
}

static async Task RejectAsync(Func<Task> action)
{
    try { await action(); }
    catch (ReleaseFailure) { return; }
    throw new InvalidOperationException("Expected a release refusal.");
}

internal sealed class FakePublicFiles(byte[] apk, byte[] metadata) : HttpMessageHandler
{
    internal int Requests { get; private set; }
    internal string? Failure { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        if (request.Method != HttpMethod.Get || request.RequestUri?.Host != "example.invalid" ||
            request.Headers.Authorization != null || request.Headers.CacheControl?.NoStore != true)
            throw new InvalidOperationException("Unexpected HTTP request.");
        var json = request.RequestUri.AbsolutePath switch
        {
            "/releases/stable/InfiniteGPU.Android-2.0.0.0.apk" => false,
            "/releases/stable/android.json" => true,
            _ => throw new InvalidOperationException("Unexpected route.")
        };
        var bytes = (json ? metadata : apk).ToArray();
        if (Failure == (json ? "manifest" : "apk")) bytes[^1] ^= 1;
        var response = new HttpResponseMessage(Failure == "redirect" ? HttpStatusCode.Redirect : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Failure == "truncated" ? bytes[..^1] : bytes)
        };
        response.Content.Headers.ContentType = new(Failure == "mime" ? "text/html" :
            json ? "application/json" : "application/vnd.android.package-archive");
        response.Content.Headers.ContentLength = bytes.Length + (Failure == "size" ? 1 : 0);
        return Task.FromResult(response);
    }
}
