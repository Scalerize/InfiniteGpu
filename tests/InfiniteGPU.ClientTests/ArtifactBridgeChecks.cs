using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Desktop.Services;
using Microsoft.UI.Xaml.Controls;

internal static partial class ArtifactChecks
{
    private static async Task BridgeAsync(CancellationToken ct)
    {
        using var bridge = new WebViewCommunicationService();
        var view = new WebView2();
        var core = view.CoreWebView2!;
        core.FailBoot = true;
        try { await bridge.AttachAsync(view); }
        catch (InvalidOperationException) { }
        core.FailBoot = false;
        await bridge.AttachAsync(view);
        Check(core.InstalledScript != null, "A failed initial bootstrap prevented the next attempt.");
        var calls = 0;
        var retries = 0;
        string rawError = @"C:\account\private\file.onnx " + Target(Key);
        bridge.RegisterMethod("sample:ok", data =>
        {
            calls++;
            return Task.FromResult<JsonNode?>(JsonValue.Create("ok"));
        });
        bridge.RegisterMethod("sample:throw", _ => throw new FileNotFoundException(rawError));
        bridge.RegisterMethod("sample:cancel", _ => throw new OperationCanceledException(rawError));
        bridge.RegisterMethod("sample:bad-result", _ => Task.FromResult<JsonNode?>(JsonValue.Create(double.NaN)));
        bridge.RegisterMethodWithObjects("runtime:parseOnnxModel", (_, files) =>
            files.Count == 1 ? Task.FromException<JsonNode?>(new IOException(rawError)) : Task.FromResult<JsonNode?>(null));
        bridge.RegisterEventHandler("error:retry", _ => { retries++; return Task.CompletedTask; });

        static string Method(string name, string id) => JsonSerializer.Serialize(new { type = "method", name, requestId = id });
        string onnx = Guid.NewGuid().ToString("D");
        core.Receive(Method("sample:throw", "1"));
        core.Receive(Method("sample:cancel", "2"));
        core.Receive(Method("missing:" + Secret, "3"));
        core.Receive(Method("runtime:parseOnnxModel", onnx), null, new object());
        core.Receive(Method("sample:bad-result", "4"));
        foreach (var (id, kind) in new[] { ("1", "DesktopBridgeError"), ("2", "AbortError"),
            ("3", "MethodNotFound"), (onnx, "DesktopBridgeError"), ("4", "DesktopBridgeError") })
        {
            Check(core.Responses.TryDequeue(out var reply), "Bridge error not returned.");
            Check(!reply!.Contains(Secret) && !reply.Contains("private") && !reply.Contains("objects.invalid") &&
                !reply.Contains("Exception"), "Raw exception details, method or credentials reached JS.");
            using var json = JsonDocument.Parse(reply);
            var result = json.RootElement;
            Check(result.GetProperty("requestId").GetString() == id && result.GetProperty("status").GetString() == "error" &&
                result.GetProperty("errorName").GetString() == kind && !result.TryGetProperty("payload", out _),
                "Unstable error contract.");
        }

        string call = Method("sample:ok", "4");
        core.Receive(call, "https://frontend.invalid.other.invalid/");
        core.Receive(call, "https://@frontend.invalid/");
        core.Receive(call, "https://frontend.invalid:8443/");
        core.Receive(Method("sample:ok", Secret));
        core.Receive(Method("sample:ok", new string('8', 4096)));
        core.Receive("""{"type":"method","type":"event","name":"sample:ok","requestId":"5"}""");
        core.Receive("{");
        core.Receive("""{"type":"method","name":"sample:ok","requestId":1}""");
        core.Receive(JsonSerializer.Serialize(new { type = "method", name = "sample:ok", requestId = "5", payload = new string('x', 160000) }));
        var frontend = core.Source;
        core.Source = BridgeOrigin.ErrorPage.AbsoluteUri;
        core.Receive(call);
        core.Receive("""{"type":"event","name":"error:retry"}""");
        core.Receive(call, frontend);
        await bridge.DispatchEventAsync("files:progress", new { phase = "saved" });
        Check(calls == 0 && retries == 1 && core.Responses.IsEmpty, "Untrusted or malformed message passed the bridge.");

        core.Source = frontend;
        var gate = new TaskCompletionSource<JsonNode?>();
        bridge.RegisterMethod("sample:pending", _ => gate.Task);
        core.Receive(Method("sample:pending", "1"));
        core.Navigate();
        gate.SetResult(JsonValue.Create(Secret));
        await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        Check(core.Responses.IsEmpty, "A stale method response crossed a page reload.");

        core.FailPosting = true;
        core.Receive(call);
        core.FailPosting = false;
        core.Receive(call);
        Check(calls == 2 && core.Responses.TryDequeue(out var valid) && valid.Contains("\"payload\":\"ok\""),
            "A failed post prevented subsequent bridge operations.");

        var staleMessage = core.PendingMessage(call);
        var staleNavigation = core.PendingNavigation();
        var replacement = new WebView2();
        var current = replacement.CoreWebView2!;
        await bridge.AttachAsync(replacement);
        Check(core.InstalledScript is null && current.InstalledScript != null, "Old bootstrap still installed.");
        var fresh = new TaskCompletionSource<JsonNode?>();
        bridge.RegisterMethod("sample:current", _ => fresh.Task);
        current.Receive(Method("sample:current", "42"));
        staleMessage();
        staleNavigation();
        fresh.SetResult(JsonValue.Create("current"));
        Check(calls == 2 && core.Responses.IsEmpty && current.Responses.TryDequeue(out var currentResult) &&
            currentResult.Contains("\"payload\":\"current\"") && current.Responses.IsEmpty,
            "A detached WebView changed the new document or received a reply.");
        var disposedMessage = current.PendingMessage(call);
        bridge.Dispose();
        disposedMessage();
        current.Receive(call);
        core.Receive(call);
        Check(calls == 2 && current.InstalledScript == null && current.Responses.IsEmpty,
            "Disposed bridge received work.");
        Console.WriteLine("PASS bridge error redaction, document isolation, safe teardown, invalid input and additional objects.");
        Console.WriteLine("PASS WinRT sender wrappers and queued events from a detached WebView.");
    }
}
