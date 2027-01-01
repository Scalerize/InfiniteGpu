using InfiniteGPU.Contracts.Models;
using System.Text;
using System.Text.Json;
using InfiniteGPU.ClientBridge;

if (args is ["--tools"] or ["--tools", "--windows"])
{
    await NativeToolTests.RunAsync(args.Length == 2);
    return;
}

if (args is ["--verify-android-kernel", var kernelPath])
{
    AndroidPackage.VerifyKernelFile(kernelPath);
    return;
}

if (args is ["--phone-policies"])
{
    PhoneCapabilityTests.Run();
    AndroidContentsTests.Run();
    return;
}

if (args is ["--phone-interruptions"])
{
    PhoneCapabilityTests.Run();
    await PhoneProviderTests.RecoveryAsync();
    return;
}

if (args is ["--phone-direct"])
{
    await PhoneProviderTests.DirectAsync();
    return;
}

if (args is ["--phone-catalog"] or ["--phone-catalog", "--physical"])
{
    using var catalogDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    await using var catalogChannel = new TestKernelHost.TestChannel();
    PortableCatalogTests.Run(catalogChannel, catalogDeadline.Token, Console.WriteLine, physical: args.Length == 2);
    return;
}

if (args is ["--phone-kernel"])
{
    await PhoneKernelTests.RunAsync();
    await PhoneProviderTests.RunAsync();
    return;
}

if (args is ["--phone-matrix"])
{
    PhoneAccelerationTests.Run();
    await PhoneCalibrationTests.RunAsync();
    return;
}

if (args is ["--phone-sharing-veto"])
{
    await PhoneSharingVetoTests.RunAsync();
    return;
}

if (args is ["--verify-litert", var extracted, var mergedManifest, var nativeReport])
{
    await AndroidPackage.VerifyLiteRtBuildAsync(extracted, mergedManifest, nativeReport);
    return;
}

if (args is ["--verify-release-images", var release, var intermediate, var framework, var imagesReport])
{
    AndroidPackage.VerifyReleaseImages(release, intermediate, framework, imagesReport);
    return;
}

if (args is [var mode, var bundle, var webRoot, var bundleTool, var javaHome, var certificate, var bundleReport] &&
    mode is "--verify-aab" or "--verify-development-aab")
{
    await AndroidPackage.VerifyPlayBundleAsync(bundle, webRoot, bundleTool, javaHome, certificate, bundleReport,
        development: mode == "--verify-development-aab");
    return;
}

if (args is ["--verify-play-splits", var sourceBundle, var set, var toolsDir, var jdk, var bundleJar, var splitCertificate, var splitReport])
{
    await AndroidPackage.VerifyPlaySplitsAsync(sourceBundle, set, toolsDir, jdk, bundleJar, splitCertificate, splitReport);
    return;
}

if (args is [var check, var apk, var reference, var buildTools, var java, var report]
    && check is "--verify-apk" or "--verify-diagnostic")
{
    await AndroidPackage.VerifyAsync(apk, reference, buildTools, java, report, check == "--verify-diagnostic");
    return;
}

var version = new Version(2, 0, 0, 0);
var windows = BridgeContract.Windows(version, true);
var desktop = BridgeContract.Windows(version, true, true);
var phone = BridgeContract.Phone(DeviceOperatingSystem.Android, version);
var all = BridgeContract.Phone(DeviceOperatingSystem.Android, version,
    MobileFeatures.FileSave | MobileFeatures.TextDecoding | MobileFeatures.ModelEditing |
    MobileFeatures.HardwareMetrics | MobileFeatures.Sharing | MobileFeatures.Tools);
var ios = BridgeContract.Phone(DeviceOperatingSystem.Ios, version);
var options = JsonSerializerOptions.Web;

if (args is ["--snapshot"])
{
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        Hosts = new[] { windows, desktop, phone, all, ios }
            .Select(host => JsonSerializer.SerializeToElement(host, BridgeJson.Default.BridgeContract)),
        Methods = BridgeContract.Members.Where(member => member.Direction == BridgeDirection.Method)
            .Select(member => member.Name),
        WebEvents = BridgeContract.Members.Where(member => member.Direction == BridgeDirection.WebEvent)
            .Select(member => member.Name),
        NativeEvents = BridgeContract.Members.Where(member => member.Direction == BridgeDirection.NativeEvent)
            .Select(member => member.Name)
    }, options));
    return;
}

void AssertBridge(bool valid)
{
    if (!valid) throw new InvalidOperationException("Bridge invariant failed.");
}

async Task Refused(BridgeError expected, Func<Task> command)
{
    try { await command(); }
    catch (BridgeException ex) when (ex.Reason == expected) { return; }
    throw new InvalidOperationException($"Expected {expected}.");
}

AssertBridge(windows.BridgeMethods.Length == 27 && desktop.BridgeMethods.Length == 33);
AssertBridge(!phone.BridgeMethods.Contains("tools:run") && !ios.BridgeMethods.Contains("tools:run")
    && all.BridgeMethods.Contains("tools:run") && windows.BridgeMethods.Contains("tools:run"));
AssertBridge(desktop.PythonDelegationVersion == 2 && desktop.BridgeMethods.Contains("runtime:quotePython") &&
    !windows.BridgeMethods.Contains("runtime:quotePython"));
AssertBridge(phone.BridgeMethods.Contains("auth:getSession") && !desktop.BridgeMethods.Contains("auth:getSession"));
AssertBridge(!phone.PythonGradients && all.PythonDelegationVersion == null && !ios.NativeUpdates);
AssertBridge(all.Allows("runtime:importOnnx", BridgeDirection.Method));
foreach (var optional in new[] { "provider:getSharing", "provider:setSharing", "hardware:getMetrics" })
{
    AssertBridge(all.Allows(optional, BridgeDirection.Method));
    AssertBridge(!phone.Allows(optional, BridgeDirection.Method));
}
AssertBridge(ClientEndpoint.Resolve("Offline", null) is null);
AssertBridge(desktop.Allows("OpenStripeConnect", BridgeDirection.Method));
foreach (var platform in new[] { phone, all, ios })
    AssertBridge(!platform.Allows("OpenStripeConnect", BridgeDirection.Method));
PhoneCapabilityTests.Run();
AssertBridge(ClientEndpoint.Resolve("Connected", ClientEndpoint.DesktopOrigin)?.OriginalString == ClientEndpoint.DesktopOrigin);
AssertBridge(ClientEndpoint.Resolve("Isolated", "https://api.mobile-1.test")?.Host == "api.mobile-1.test");
foreach (var (profile, endpoint) in new[]
{
    ("Offline", ClientEndpoint.DesktopOrigin), ("other", ""), ("Connected", ""),
    ("Connected", "https://api.test"), ("Isolated", ClientEndpoint.DesktopOrigin),
    ("Isolated", "http://api.test"), ("Isolated", "https://api.test:443"), ("Isolated", "https://api.test/"),
    ("Isolated", "https://-api.test"), ("Isolated", "https://a..test"), ("Isolated", "https://api.test?x=.test"),
    ("Isolated", "https://api@account.test"), ("Isolated", "https://localhost"), ("Isolated", "https://.test")
})
{
    try { ClientEndpoint.Resolve(profile, endpoint); throw new InvalidOperationException("Origin unexpectedly accepted."); }
    catch (ArgumentException) { }
}
foreach (var blocked in new[] { "runtime:preparePython", "runtime:quotePython", "runtime:startPython", "runtime:savePythonResults", "runtime:localModule",
    "runtime:prepareTraining", "updates:start", "updates:open", "auth:unknown", "FILES:save", "runtime:prepareModuleTraining" })
    AssertBridge(!all.Allows(blocked, BridgeDirection.Method));

var origin = new BridgeOrigin(new Uri("https://client.test/"));
var frame = new BridgeFrame("https://client.test", "https://client.test/studios?page=2", true);
AssertBridge(origin.Accepts(frame));
foreach (var forbidden in new[] { "file:///index.html", "https://client.test.evil/", "https://client.test:444/",
    "https://client.test@evil/", "https://@client.test/", "http://client.test/", "https://client.test\\@evil/" })
{
    AssertBridge(!origin.Accepts(frame with { Source = forbidden }));
    AssertBridge(!origin.Accepts(frame with { DocumentSource = forbidden }));
}
AssertBridge(BridgeOrigin.StripeDestination("https://connect.stripe.com/path") != null);
AssertBridge(BridgeOrigin.StripeDestination("https://connect.stripe.com@evil/path") == null);
AssertBridge(BridgeOrigin.StripeDestination("https://connect.stripe.com.evil/path") == null);

using var page = new BridgeDocument(origin, all);
byte[] Envelope(BridgeDocument document, string id, string name = "app:getVersion", object? payload = null,
    string kind = "method", int revision = 1) =>
    JsonSerializer.SerializeToUtf8Bytes(new { version = revision, document.DocumentId, requestId = id,
        type = kind, name, payload }, options);

int calls = 0;
Task<int> Dispatch(BridgeDocument document, byte[] request, BridgeFrame? source = null) =>
    document.DispatchAsync(source ?? frame, request, (call, ct) => Task.FromResult(++calls));

var first = Envelope(page, "1");
await Refused(BridgeError.Origin, () => Dispatch(page, first, frame with { IsMainFrame = false }));
await Refused(BridgeError.Origin, () => Dispatch(page, first, frame with { DocumentSource = "https://other.test/" }));
await Refused(BridgeError.InvalidMessage, () => Dispatch(page, new byte[BridgeContract.MaxMessageBytes + 1]));
await Refused(BridgeError.InvalidMessage, () => Dispatch(page, Envelope(page, "1", revision: 2)));
await Refused(BridgeError.InvalidMessage, () => Dispatch(page, Envelope(page, "01")));
var duplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(first).Replace("\"version\":1", "\"version\":1,\"version\":1"));
await Refused(BridgeError.InvalidMessage, () => Dispatch(page, duplicate));
await Refused(BridgeError.Unsupported, () => Dispatch(page, Envelope(page, "1", "runtime:localModule")));
await Refused(BridgeError.Unsupported, () => Dispatch(page, Envelope(page, "1", "app:resume", kind: "event")));
await Refused(BridgeError.Unsupported, () => Dispatch(page, Envelope(page, "1", "frontend:ready")));
AssertBridge(await Dispatch(page, first) == 1);
await Refused(BridgeError.Replay, () => Dispatch(page, first));
await Refused(BridgeError.InvalidMessage, () => Dispatch(page, Envelope(page, "2", payload: new { fake = true })));
await Refused(BridgeError.Unsupported, () => Dispatch(page,
    Envelope(page, "3", "OpenStripeConnect", new { url = "https://elsewhere.test/" })));
await Refused(BridgeError.InvalidMessage, () => Dispatch(page,
    Envelope(page, "4", "app:changeTheme", new { isDark = false, extra = 1 }, "event")));
AssertBridge(await Dispatch(page, Envelope(page, "5", "app:changeTheme", new { isDark = false }, "event")) == 2);
AssertBridge(calls == 2);

// The integrated Android client can identify local hardware without enabling provider controls.
var inventoryOnly = BridgeContract.Phone(DeviceOperatingSystem.Android, version, MobileFeatures.HardwareMetrics);
using (var inventory = new BridgeDocument(origin, inventoryOnly))
{
    AssertBridge(inventoryOnly.BridgeMethods.Contains("hardware:getMetrics"));
    AssertBridge(!inventoryOnly.BridgeMethods.Any(name => name.StartsWith("provider:", StringComparison.Ordinal)));
    await Refused(BridgeError.Unsupported, () => Dispatch(inventory, Envelope(inventory, "1", "provider:getSharing")));
    await Refused(BridgeError.Unsupported, () => Dispatch(inventory,
        Envelope(inventory, "2", "provider:setSharing", new { enabled = true, generation = 1 })));
    AssertBridge(calls == 2);
}

using var deadline = new BridgeDocument(origin, phone, TimeSpan.FromMilliseconds(50));
static async Task<int> WaitForCancellation(BridgeCall call, CancellationToken ct)
{
    await Task.Delay(Timeout.Infinite, ct);
    return 0;
}
await Refused(BridgeError.Timeout, () => deadline.DispatchAsync(frame, Envelope(deadline, "1"), WaitForCancellation));
var pending = page.DispatchAsync(frame, Envelope(page, "6"), WaitForCancellation);
page.Dispose();
await Refused(BridgeError.Disconnected, () => pending);
await Refused(BridgeError.Disconnected, () => Dispatch(page, Envelope(page, "7")));
await Refused(BridgeError.Replay, () => Dispatch(deadline, first));

using var adapter = new BridgeDocument(origin, all);
var source = ArtifactReference.Create(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Output, "result", "npy");
await Dispatch(adapter, Envelope(adapter, "1", "files:save", new FileRequest(Guid.NewGuid(), source)));
await Refused(BridgeError.InvalidMessage, () => Dispatch(adapter,
    Envelope(adapter, "2", "files:save", new FileRequest(Guid.NewGuid(), "https://other.test/model"))));
var decoder = new PinnedTokenDecoder("owner/model", new('a', 40), "model.onnx", new('b', 64),
    new TokenDecoder("Tokenizer", new('c', 64), new('d', 64), 100, 8));
await Dispatch(adapter, Envelope(adapter, "3", "runtime:decodeText", new DecodeTextRequest(Guid.NewGuid(), decoder, [4, 7])));
await Refused(BridgeError.InvalidMessage, () => Dispatch(adapter,
    Envelope(adapter, "4", "runtime:decodeText", new DecodeTextRequest(Guid.NewGuid(), decoder, [101]))));
await Refused(BridgeError.InvalidMessage, () => Dispatch(adapter,
    Envelope(adapter, "5", "auth:setToken", new { token = (string?)null })));

using var observer = new BridgeDocument(origin, all);
var preferences = new ShareSettings(1, 1, 2, true, false, 0.1m, 2);
Task<bool> Share(string id, ShareRequest update) =>
    observer.DispatchAsync(frame, Envelope(observer, id, "provider:setSharing", update), (call, ct) =>
    {
        var change = call.Read(BridgeJson.Default.ShareRequest);
        change.Validate(3, 3, 8, 2);
        return Task.FromResult(true);
    });
AssertBridge(await Share("1", new(true, 3, preferences)));
AssertBridge(await Share("2", new(false, 3)));
await Refused(BridgeError.InvalidMessage, () => Share("3", new(true, 2, preferences)));
await Refused(BridgeError.InvalidMessage, () => Share("4", new(true, 3, preferences with { Threads = 8 })));
await Refused(BridgeError.InvalidMessage, () => Share("5", new(true, 3, preferences with { ConsentVersion = 1 })));
await Refused(BridgeError.InvalidMessage, () => Share("6", new(true, 3)));

var store = new TestAccount();
await using var accounts = new ClientSessions(store, store, store);
var token = Guid.NewGuid().ToString("N");
store.Identities[token] = "one";
var login = new SessionUpdate(1, new ClientUser("one", "Provider"), token);
AssertBridge(await observer.DispatchAsync(frame, Envelope(observer, "7", "auth:setToken", login), (call, ct) =>
    accounts.UpdateAsync(observer, call.Read(BridgeJson.Default.SessionUpdate), ct)));
AssertBridge(store.Starts == 1 && store.Record?.User.Id == "one" && !store.Lifetime.IsCancellationRequested);
AssertBridge(!login.ToString().Contains(token) && !store.Record!.ToString().Contains(token));
var oldLifetime = store.Lifetime;
observer.Dispose();
using var reloaded = new BridgeDocument(origin, phone);
AssertBridge(await accounts.RestoreAsync(reloaded) == store.Record && store.Starts == 1);
AssertBridge(await accounts.UpdateAsync(reloaded, login) && store.Starts == 1);
AssertBridge(await accounts.UpdateAsync(reloaded, new SessionUpdate(3, null, null)));
AssertBridge(store.Record == null && oldLifetime.IsCancellationRequested && store.Released.SequenceEqual(["one"]));
AssertBridge(!await accounts.UpdateAsync(reloaded, login with { Revision = 2 }));
AssertBridge(!await accounts.UpdateAsync(reloaded, login with { Revision = 6, User = new("other", "Provider") }));
AssertBridge(!await accounts.UpdateAsync(reloaded, login with { Revision = 5 }));
AssertBridge(store.Record == null && store.Starts == 1);
AssertBridge(await accounts.UpdateAsync(reloaded, login with { Revision = 7 }));
await accounts.RevokeAsync(Guid.NewGuid().ToString());
AssertBridge(store.Record != null);
await accounts.RevokeAsync(token);
AssertBridge(store.Record == null && store.Lifetime.IsCancellationRequested);
store.Record = new ClientSession(new("expired", "Requestor"), Guid.NewGuid().ToString("N"));
AssertBridge(await accounts.RestoreAsync(reloaded) == null && store.Record == null);
Console.WriteLine("PASS bridge capabilities, trusted origins, typed envelopes, deadlines, replay, sharing and session isolation.");
await GpuDiscoveryTests.RunAsync();
AndroidContentsTests.Run();
await PhoneSharingVetoTests.RunAsync();
await PhoneProviderTests.RunAsync();
await PhoneKernelTests.RunAsync();
PhoneAccelerationTests.Run();
await PhoneCalibrationTests.RunAsync();
