using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.WebViewTests;

internal sealed record WanExchange(string Path, JsonElement Body, string CreatePath, JsonElement CreateBody);

/// <summary>Accept exactly one synthetic quote and its matching creation per wizard.</summary>
internal sealed class WanRequests(CoreWebView2 core, Evidence proof, CatalogReplay catalog)
{
    internal const string Prompt = "Blue paper boat on a pond";
    // Same 1 x 1 PNG as DispatchTests/ApiFileScenarios.Pipelines.cs.
    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string Blob = "https://infinitegpu.blob.core.windows.net/offline/input.png";
    private readonly Exchange captured = catalog.Cases.Single(c => c[0].Repository == ModelFixture.Wan).Single();
    private readonly HashSet<Guid> taskIds = [];
    private string root = "";
    private string? artifact;
    private Guid uploadTask, quoteId;
    private JsonElement? quote;
    private bool image;

    internal string Revision => captured.Response.GetProperty("revision").GetString()!;
    internal bool Submitted { get; private set; }

    internal void Begin(string prefix, bool withImage)
    {
        root = prefix;
        image = withImage;
        artifact = null;
        quote = null;
        Submitted = false;
    }

    internal Exchange Inspect(JsonElement request)
    {
        // React Query may reuse the same signature across consecutive wizards.
        if (captured.Status != 200 || !CatalogReplay.EquivalentRequest(captured.Request, request))
            throw new SmokeFailure("The Wan inspection does not match the recorded request.");
        return captured;
    }

    internal object Post(string path, CoreWebView2WebResourceRequest request)
    {
        var body = ModelFixture.ReadRequest(request.Content);
        Guid task = body.GetProperty("taskId").GetGuid();
        if (Submitted || task == Guid.Empty || taskIds.Contains(task))
            throw new SmokeFailure("Unexpected repeated submission or task ID.");
        if (path == root + "/tasks/upload-url" && image && artifact == null && quote == null)
        {
            Guid part = body.GetProperty("subtaskId").GetGuid();
            if (part == Guid.Empty || !JsonElement.DeepEquals(body, JsonSerializer.SerializeToElement(new
                { taskId = task, subtaskId = part, fileType = 1, inputName = "image", fileExtension = "png" })))
                throw new SmokeFailure("Unexpected file slot.");
            uploadTask = task;
            artifact = $"/api/tasks/artifact?taskId={task}&subtaskId={part}&fileType=1&inputName=image&fileExtension=png";
            return new { uploadUri = Blob, blobUri = artifact, expiresAtUtc = DateTime.UtcNow.AddMinutes(5) };
        }

        string create = root + "/model-runs";
        decimal maximum = root == "/api/personal" ? 0m : 0.00072m;
        if (path == create + "/quote" && quote == null)
        {
            if (image && (artifact == null || uploadTask != task))
                throw new SmokeFailure("The quote does not own its input image.");
            CheckQuote(body, task);
            quote = body;
            quoteId = Guid.NewGuid();
            return new { quoteId, expiresAtUtc = DateTime.UtcNow.AddMinutes(5),
                maximumUsd = maximum.ToString(System.Globalization.CultureInfo.InvariantCulture),
                unit = "item", units = 1, outputUnits = 0, profile = "cpu", transfersBilled = false };
        }
        if (path != create || quote is not { } original || request.Headers.GetHeader("Idempotency-Key") != task.ToString())
            throw new SmokeFailure("Wrong destination, missing quote or invalid idempotency key.");
        var expected = JsonNode.Parse(original.GetRawText())!;
        expected["run"]!["quoteId"] = quoteId;
        expected["run"]!["max_cost_usd"] = maximum;
        if (!JsonElement.DeepEquals(body, JsonSerializer.SerializeToElement(expected)))
            throw new SmokeFailure("Submission changed the reviewed request or maximum.");
        proof.Runs!.Add(new(create + "/quote", original, create, body));
        taskIds.Add(task);
        Submitted = true;
        return new { taskId = task, status = "Queued" };
    }

    private void CheckQuote(JsonElement body, Guid task)
    {
        // The entire envelope must match the synthetic fields before it can enter the replay file.
        object Field(string name, string kind, string? format, bool optional, int maxBytes) =>
            new { name, kind, format, optional, maxBytes, dataType = (string?)null, shape = (int[]?)null };
        var inputs = new List<object>();
        var values = new Dictionary<string, string> { ["prompt"] = Prompt };
        if (image)
        {
            inputs.Add(Field("image", "image", "png,jpg,jpeg,webp", false, 16777216));
            values.Add("image", artifact!);
        }
        inputs.Add(Field("prompt", "text", null, image, 65536));
        var outputs = new[] { new { name = "video", kind = "binary", format = "mp4", optional = false,
            maxBytes = (int?)null, dataType = (string?)null, shape = (int[]?)null, @fixed = (string?)null } };
        var definition = new
        {
            source = "pipeline", model = ModelFixture.Wan, revision = Revision,
            pipeline = image ? "image-to-video" : "text-to-video", inputs, outputs,
            maxItems = 1, maxNewTokens = 128, contextTokens = 0, workerCount = 0
        };
        var expected = JsonSerializer.SerializeToElement(new { taskId = task, definition, run = new { inputs = values } });
        if (!JsonElement.DeepEquals(expected, body))
            throw new SmokeFailure("React quote differs from the pinned Wan signature, input or automatic placement.");
    }

    internal async Task AttachImageAsync()
    {
        proof.Measure("input.png", Convert.FromBase64String(Pixel));
        // Use the real React file input. Keep the synthetic PUT in memory, with no change to the network CSP.
        var attached = await core.ExecuteScriptAsync($$"""
            (() => {
              const inputs = document.querySelectorAll('[role="dialog"] input[type="file"]');
              if (inputs.length !== 1) return false;
              const data = new DataTransfer();
              const png = new File([Uint8Array.from(atob("{{Pixel}}"), c => c.charCodeAt(0))],
                "input.png", {type:"image/png"});
              data.items.add(png);
              inputs[0].files = data.files;
              inputs[0].dispatchEvent(new Event("change", {bubbles:true}));
              const previous = window.fetch;
              window.offlineUpload = false;
              window.fetch = async (target, options) => {
                if (String(target) !== "{{Blob}}") return previous(target, options);
                const headers = new Headers(options.headers);
                if (options.method !== "PUT" || options.credentials !== "omit" || headers.has("authorization") ||
                    headers.get("x-ms-blob-type") !== "BlockBlob" || options.body.size !== png.size ||
                    btoa(String.fromCharCode(...new Uint8Array(await options.body.arrayBuffer()))) !== "{{Pixel}}")
                  throw new Error("Unexpected upload");
                window.offlineUpload = true;
                window.fetch = previous;
                return new Response(null, {status:201});
              };
              return true;
            })()
            """);
        if (attached != "true") throw new SmokeFailure("Expected a single image input.");
    }

    internal async Task VerifyUploadAsync()
    {
        if (image && await core.ExecuteScriptAsync("window.offlineUpload") != "true")
            throw new SmokeFailure("Missing simulated PNG transfer.");
    }
}
