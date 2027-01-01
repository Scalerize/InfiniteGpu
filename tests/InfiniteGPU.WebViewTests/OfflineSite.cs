using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.WebViewTests;

/// <summary>Serve production bytes in memory. Unrecognized requests always fail.</summary>
internal sealed class OfflineSite(CoreWebView2 core, Evidence proof, CatalogReplay? replay, WanRequests? requests,
    string bundle) : IDisposable
{
    internal const string Origin = "https://desktop.test";
    internal const string Start = Origin + "/requests";
    private const string Api = "https://api.infinite-gpu.scalerize.fr";
    private readonly string Headers = "Cache-Control: no-store\r\nAccess-Control-Allow-Origin: " + proof.Origin +
        "\r\nAccess-Control-Allow-Credentials: true\r\nAccess-Control-Allow-Methods: OPTIONS, GET, POST, PUT\r\n" +
        "Access-Control-Allow-Headers: authorization, content-type, x-requested-with, x-signalr-user-agent";
    private const string Policy = "Content-Security-Policy: default-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; connect-src 'self' " + Api + "; worker-src 'none'; form-action 'none'; base-uri 'none'\r\n";
    private readonly DesktopFixture desktop = new(core, proof);
    private CoreWebView2Deferral? pending;

    internal async Task InstallAsync()
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += Serve;
        core.NavigationStarting += (_, e) =>
        {
            if (e.Uri == proof.Entry) return;
            e.Cancel = true;
            proof.Fail("Unexpected navigation.");
        };
        core.NewWindowRequested += (_, e) => { e.Handled = true; proof.Fail("Unexpected popup."); };
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => { e.Cancel = true; proof.Fail("Unexpected download."); };
        core.ProcessFailed += (_, _) => proof.Fail("WebView2 process failure.");
        await desktop.InstallAsync();
    }

    private void Serve(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var request = e.Request;
        var uri = new Uri(request.Uri);
        string path = uri.AbsolutePath;
        string host = uri.GetLeftPart(UriPartial.Authority);
        string method = request.Method;
        CoreWebView2WebResourceResponse Response(byte[] bytes, string mime, int status = 200) =>
            core.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), status,
                status switch { 200 => "OK", 204 => "No Content", 422 => "Unprocessable Entity", _ => "Forbidden" },
                Headers + (requests == null ? "" : ", idempotency-key") + "\r\n" +
                (mime == "text/html" ? Policy : "") + "Content-Type: " + mime + "\r\n");
        // Start closed, including if reading an asset or the body fails.
        e.Response = Response([], "text/plain", 403);
        try
        {
            if (host == proof.Origin && method == "GET" && (request.Uri == proof.Entry ||
                    Regex.IsMatch(path, @"^/assets/[a-zA-Z0-9._-]+\.(js|css|png|svg|woff2|webp)$")))
            {
                string name = request.Uri == proof.Entry ? "index.html" : path[1..];
                byte[] bytes = File.ReadAllBytes(Path.Combine(bundle, name));
                proof.Measure(name, bytes);
                e.Response = Response(bytes, Path.GetExtension(name) switch
                {
                    ".html" => "text/html", ".js" => "application/javascript", ".css" => "text/css",
                    ".png" => "image/png", ".svg" => "image/svg+xml", ".woff2" => "font/woff2",
                    ".webp" => "image/webp", _ => throw new SmokeFailure("Unexpected asset.")
                });
                return;
            }
            // The browser test bundle was compiled against the same fake loopback origin as its HTML.
            if (host != Api && !(proof.Preview && host == proof.Origin))
                throw new SmokeFailure("Blocked a non-fixture destination.");
            if (method == "OPTIONS")
            {
                e.Response = Response([], "text/plain", 204);
                return;
            }
            if (request.Headers.GetHeader("Authorization") != "Bearer offline-selector")
                throw new SmokeFailure("Expected the temporary test identity only.");
            if (method == "PUT" && path == "/api/subtasks/devices")
            {
                var body = ModelFixture.ReadRequest(request.Content);
                if (body.EnumerateObject().Count() != 2 || body.GetProperty("identifier").GetString() != "local-desktop" ||
                    body.GetProperty("operatingSystem").GetString() != "windows")
                    throw new SmokeFailure("Expected only the synthetic Windows device.");
                proof.Routes.Add($"{method} {path}");
                e.Response = Response([], "text/plain", 204);
                return;
            }
            object data;
            int status = 200;
            bool delay = false;
            if (proof.Tools && method == "GET" && path.StartsWith("/api/studios", StringComparison.Ordinal))
                data = ToolsScenario.Reply(path);
            else if (!proof.Tools && path == "/api/models/inspect" && method == "POST")
            {
                var body = ModelFixture.ReadRequest(request.Content);
                if (replay != null)
                {
                    var exchange = requests?.Inspect(body) ?? replay.Match(body);
                    proof.Inspections.Add(exchange.Model);
                    data = exchange.Response;
                    status = exchange.Status;
                }
                else
                {
                    var response = ModelFixture.Inspect(body);
                    proof.Inspections.Add(response.Model);
                    data = response.Signature;
                    delay = response.Model == ModelFixture.Delayed;
                }
            }
            else if (replay != null && method == "GET" && path == "/api/task-limits") data = replay.Limits;
            else if (method == "GET" && path == "/api/subtasks/devices")
                data = new { items = new[] { new { id = "test-pc", displayName = "Offline PC", connected = true, isCurrent = true } } };
            else if (requests != null && method == "POST" && path.StartsWith("/api/", StringComparison.Ordinal))
                data = requests.Post(path, request);
            else data = Reply(method, path);
            proof.Routes.Add($"{method} {path}");
            e.Response = Response(JsonSerializer.SerializeToUtf8Bytes(data), "application/json", status);
            if (delay)
            {
                if (pending != null) throw new SmokeFailure("Duplicate pending inspection.");
                pending = e.GetDeferral();
            }
        }
        catch (Exception error)
        {
            proof.Fail(error is SmokeFailure ? error.Message :
                $"Offline response failed ({error.GetType().Name}, {error.TargetSite?.Name}).");
        }
    }

    private static object Reply(string method, string path) => (method, path) switch
    {
        ("GET", "/api/task-limits") => TaskLimits(),
        ("GET", "/api/tasks/my-tasks") => Array.Empty<object>(),
        ("GET", "/api/tasks/my-tasks/summary") => new { active = 0, requested24h = 0, completed24h = 0, chargedUsd = 0 },
        ("GET", "/api/tasks/requestor-intake") => new
        {
            connectedNodes = 1, tasksPerHour = 0, totalProvidedTasks = 0, availableTasks = 0,
            providerEarningsUsd24h = 0, completionCountLastHour = 0, measuredAtUtc = DateTime.UtcNow
        },
        ("GET", "/api/finance/summary") => new { balance = 0, reservedUsd = 0, withdrawableBalance = 0, ledger = Array.Empty<object>() },
        ("POST", "/taskhub/negotiate") => new
        {
            connectionId = "fixture", connectionToken = "fixture", negotiateVersion = 1,
            availableTransports = new[] { new { transport = "WebSockets", transferFormats = new[] { "Text", "Binary" } } }
        },
        _ => throw new SmokeFailure("Blocked an unexpected API request.")
    };

    private static JsonNode TaskLimits()
    {
        using var settings = File.OpenRead("backend/InfiniteGPU.Backend/appsettings.json");
        var limits = JsonNode.Parse(settings)!["TaskLimits"]!;
        // Match the camel-cased limits used by the browser fixture. Never serialize other settings.
        return ConvertKeys(limits);
        static JsonNode ConvertKeys(JsonNode node)
        {
            if (node is not JsonObject fields) return node.DeepClone();
            var result = new JsonObject();
            foreach (var (name, value) in fields)
                result[char.ToLowerInvariant(name[0]) + name[1..]] = value == null ? null : ConvertKeys(value);
            return result;
        }
    }

    internal async Task VerifyCancellationAsync()
    {
        if (pending == null) throw new SmokeFailure("No pending model inspection.");
        await desktop.Aborted.Task.WaitAsync(TimeSpan.FromSeconds(8));
        CompleteInspection();
    }

    public void Dispose()
    {
        desktop.Dispose();
        core.WebResourceRequested -= Serve;
        CompleteInspection();
    }

    private void CompleteInspection()
    {
        var held = pending;
        pending = null;
        held?.Complete();
    }

    internal void CheckTraffic()
    {
        if (proof.Failure != null) throw new SmokeFailure(proof.Failure);
        if (!proof.Methods.Contains("app:getVersion") || !proof.Methods.Contains("auth:setToken") ||
            !proof.Sha256.Keys.Any(name => name.EndsWith(".js", StringComparison.Ordinal)) ||
            !proof.Sha256.Keys.Any(name => name.EndsWith(".css", StringComparison.Ordinal)))
            throw new SmokeFailure("Incomplete production application or native bridge handshake.");
        proof.Pass("Local assets, production bridge and restricted API traffic");
    }
}
