using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.TestHost;

/// <summary>Observe test grants in memory. Payloads, prompts and authorization data are never logged.</summary>
internal static class ComputeLeaseProbe
{
    private static int _verified;

    internal static void Verify(ExecutionRequestedDto grant)
    {
        if (grant.LeaseId == Guid.Empty || grant.Subtask.ExecutionSpec?.RunMode is not
            ("language-stage" or "compile" or "inference" or "training" or "training-step" or
             "training-stage" or "training-aggregate"))
            throw new InvalidDataException("Expected a native compute grant.");
        Inspect(JsonSerializer.SerializeToElement(grant, JsonSerializerOptions.Web), 0);
        Interlocked.Increment(ref _verified);
    }

    internal static void Report()
    {
        NegativeControls();
        int count = Volatile.Read(ref _verified);
        if (count == 0) throw new InvalidDataException("No compute grants were inspected.");
        Console.WriteLine($"Verified native grants, total={count}, dataOnly=True.");
    }

    private static void Inspect(JsonElement value, int depth)
    {
        if (depth > 64) throw new InvalidDataException("Nested test grant is too deep.");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in value.EnumerateObject())
                {
                    if (member.Name.ToLowerInvariant() is "python" or "pythonpath" or "pythonhome" or
                        "pythonruntime" or "script" or "scripturl" or "pythoncode" or "runtimeurl" or
                        "interpreter" or "entrypoint" or "requirements" or "modulebundle")
                        throw Unexpected();
                    Inspect(member.Value, depth + 1);
                }
                break;
            case JsonValueKind.Array:
                foreach (var child in value.EnumerateArray()) Inspect(child, depth + 1);
                break;
            case JsonValueKind.String:
                string text = value.GetString()!.Trim();
                if (text.Length == 0) return;
                if (text[0] is '{' or '[')
                {
                    using var nested = JsonDocument.Parse(text);
                    Inspect(nested.RootElement, depth + 1);
                }
                else if (text.StartsWith(ArtifactReference.Path + "?", StringComparison.Ordinal))
                {
                    if (!ArtifactReference.TryParse(text, out var address)) throw Unexpected();
                    if (address.FileExtension is not ("txt" or "jsonl"))
                        VerifyDataExtension(address.FileExtension);
                }
                else
                {
                    string reference = Uri.UnescapeDataString(text).Split(['?', '#'], 2)[0];
                    if (Path.GetExtension(reference).ToLowerInvariant() is
                        ".py" or ".pyw" or ".pyd" or ".pyz" or ".pyc" or ".whl" or ".pth" or ".zip" or
                        ".exe" or ".dll" or ".so" or ".sh" or ".bat" or ".cmd" or ".ps1" or ".js" ||
                        reference.EndsWith("runtime.index", StringComparison.OrdinalIgnoreCase) ||
                        reference.StartsWith("python ", StringComparison.OrdinalIgnoreCase) ||
                        reference.StartsWith("python3 ", StringComparison.OrdinalIgnoreCase) ||
                        reference.StartsWith("#!", StringComparison.Ordinal))
                        throw Unexpected();
                }
                break;
        }
    }

    internal static void VerifyDataExtension(string extension)
    {
        if (extension.ToLowerInvariant() is not ("onnx" or "npy" or "igt" or "json" or
            "ckpt" or "bin" or "gguf" or "safetensors"))
            throw Unexpected();
    }

    internal static void NegativeControls()
    {
        var script = ArtifactReference.Create(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Model, "model", "py");
        foreach (var forbidden in new[]
        {
            script, "capture/runtime.index", "converter%2ezip", "model%2epy?version=1", "python -m worker",
            """{"script":"pass"}""", """{"payload":"{\"runtimeUrl\":\"worker\"}"}"""
        })
        {
            try { Inspect(JsonSerializer.SerializeToElement(forbidden), 0); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("The transport probe missed a non-compute payload.");
        }
    }

    private static InvalidDataException Unexpected() =>
        new("A compute grant or transfer contains a reference to a script or runtime.");
}
