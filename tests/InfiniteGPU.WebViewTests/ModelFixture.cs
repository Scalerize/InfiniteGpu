using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace InfiniteGPU.WebViewTests;

internal static class ModelFixture
{
    internal const string Wan = "Wan-AI/Wan2.2-TI2V-5B";
    internal const string Delayed = "offline-lab/Pending-video-model";
    internal static string Revision(string model) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(model)))[..40];

    internal static JsonElement ReadRequest(Stream body)
    {
        // The WebView2 IStream projection does not implement seeking or reporting a length.
        // Read a bounded body sequentially and parse only the bytes actually delivered.
        using var bytes = new MemoryStream();
        var buffer = new byte[1024];
        int count;
        while ((count = body.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (bytes.Length + count > 8192) throw new SmokeFailure("Oversized model inspection.");
            bytes.Write(buffer, 0, count);
        }
        return JsonElement.Parse(bytes.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    // Same response for any repository, following frontend/tests/access.fixture.mjs.
    internal static (string Model, object Signature) Inspect(JsonElement root)
    {
        string model = root.GetProperty("model").GetString()!;
        foreach (var key in new[] { "revision", "pipeline", "source", "componentPins", "adapter" })
            if (root.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null)
                throw new SmokeFailure("A previous model or task was retained in the inspection request.");

        var prompt = new { name = "prompt", kind = "text" };
        var outputs = new[] { new { name = "video", kind = "binary", format = "mp4" } };
        const string source = "pipeline", runtime = "dotnet-pipelines-v2", pipeline = "text-to-video";
        var inputs = new[] { prompt };
        object[] operations = [
            new { source, runtime, pipeline, inputs, outputs, distributed = true },
            new { source, runtime, pipeline = "image-to-video", outputs, distributed = true,
                supportsGuidancePair = true, inputs = new object[] {
                    new { name = "image", kind = "image", format = "png" },
                    new { prompt.name, prompt.kind, optional = true }
                } }
        ];
        return (model, new { model, revision = Revision(model), source, runtime, pipeline, inputs, outputs,
            distributed = true, operations });
    }
}
