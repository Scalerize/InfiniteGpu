using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

public sealed class InputParsingService(ArtifactClient artifacts, TokenizerService tokenizer, ExecutionSettings settings)
{
    public Task<List<NamedOnnxValue>> BuildNamedInputsAsync(string? parametersJson, CancellationToken cancellationToken,
        string? authToken = null, byte[]? modelBytes = null) =>
        BuildAsync(parametersJson, false, modelBytes, authToken, cancellationToken);

    public Task<List<NamedOnnxValue>> BuildNamedOutputsAsync(string? parametersJson, CancellationToken cancellationToken,
        string? authToken = null) =>
        BuildAsync(parametersJson, true, null, authToken, cancellationToken);

    private async Task<List<NamedOnnxValue>> BuildAsync(string? json, bool targets, byte[]? model,
        string? authToken, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var values = new List<NamedOnnxValue>();
        if (string.IsNullOrWhiteSpace(json)) return values;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var declarations = ModelInputs.Read(model, ct);
        var names = new HashSet<string>(StringComparer.Ordinal);
        int remaining = checked(settings.MaxInputMiB * 1048576);
        await AppendAsync("training", targets ? "outputs" : "inputs").ConfigureAwait(false);
        if (values.Count == 0) await AppendAsync("inference", targets ? "outputs" : "bindings").ConfigureAwait(false);
        return values;

        async Task AppendAsync(string section, string field)
        {
            if (!root.TryGetProperty(section, out var group) || group.ValueKind != JsonValueKind.Object ||
                !group.TryGetProperty(field, out var bindings) || bindings.ValueKind == JsonValueKind.Null) return;
            foreach (var binding in bindings.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                string? name = Text(binding, "tensorName");
                string? reference = Text(binding, "fileUrl");
                bool inline = binding.TryGetProperty("payload", out var value) && value.ValueKind != JsonValueKind.Null;
                if (targets && !inline && string.IsNullOrWhiteSpace(reference)) continue;
                if (string.IsNullOrWhiteSpace(name) || !names.Add(name))
                    throw new InvalidDataException("A binding is unnamed or duplicated.");
                declarations.TryGetValue(name, out var declaration);
                int type = declaration?.Type?.TensorType?.ElemType ?? 0;
                var tensor = !string.IsNullOrWhiteSpace(reference)
                    ? await DownloadAsync(name, reference, binding, declaration, authToken, remaining, ct).ConfigureAwait(false)
                    : inline ? Inline(name, binding, value, type, remaining, ct)
                    : throw new InvalidDataException("Missing input payload.");
                var layout = TensorLayout.ReadInputs(new[] { tensor })[name];
                if (type != 0 && type != layout.ElementType) throw new InvalidDataException("Input type does not match model.");
                if (layout.ByteCount > remaining) throw TensorCodec.Oversize();
                remaining -= (int)layout.ByteCount;
                values.Add(tensor);
            }
        }
    }

    private async Task<NamedOnnxValue> DownloadAsync(string name, string reference, JsonElement binding,
        ValueInfoProto? declaration, string? authToken, int remaining, CancellationToken ct)
    {
        var format = Format(binding, reference);
        var digest = Text(binding, "sha256");
        var data = await artifacts.DownloadAsync(reference, authToken, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (digest is not null || format == "igt") TensorCodec.Verify(data, digest);
        switch (format)
        {
            case "igt":
                if (data.LongLength > (long)remaining + 8 + 4 * TensorLayout.MaxRank) throw TensorCodec.Oversize();
                return TensorCodec.DecodeOwned(name, data);
            case "npy":
            case "" when NumpyTensor.IsNpy(data):
                if (data.LongLength > (long)remaining + ushort.MaxValue + 12) throw TensorCodec.Oversize();
                return NumpyTensor.DecodeOwned(name, data);
            case "npz":
                return await NumpyTensor.FromArchiveAsync(name, data, remaining, ct).ConfigureAwait(false);
            case "json":
                if (data.Length > JsonTensor.MaximumJsonBytes) throw TensorCodec.Oversize();
                using (var doc = JsonDocument.Parse(data))
                    return JsonTensor.Decode(name, doc.RootElement, declaration?.Type?.TensorType?.ElemType ?? 0, remaining, ct);
            case "txt":
                if (data.Length > JsonTensor.MaximumJsonBytes) throw TensorCodec.Oversize();
                return Tokenize(name, binding, Encoding.UTF8.GetString(data), remaining);
            default:
                return MediaTensor.Decode(name, data, format, declaration, remaining, ct);
        }
    }

    private NamedOnnxValue Inline(string name, JsonElement binding, JsonElement payload,
        int type, int remaining, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.String) return JsonTensor.Decode(name, payload, type, remaining, ct);
        var text = payload.GetString()!;
        if (text.Length > JsonTensor.MaximumJsonBytes) throw TensorCodec.Oversize();
        if (binding.TryGetProperty("payloadType", out var kind) &&
            (kind.ToString().Equals("Text", StringComparison.OrdinalIgnoreCase) || kind.ToString() == "1"))
            return Tokenize(name, binding, text, remaining);
        using var document = JsonDocument.Parse(text);
        return JsonTensor.Decode(name, document.RootElement, type, remaining, ct);
    }

    private NamedOnnxValue Tokenize(string name, JsonElement binding, string text, int remaining)
    {
        int length = binding.TryGetProperty("maxLength", out var maximum) ? maximum.GetInt32() : 512;
        if (length < 0 || length > remaining / sizeof(long) || text.Length > remaining / sizeof(long))
            throw TensorCodec.Oversize();
        bool special = !binding.TryGetProperty("addSpecialTokens", out var add) || add.GetBoolean();
        bool padding = binding.TryGetProperty("padding", out var pad) && pad.GetBoolean();
        var ids = tokenizer.Encode(text, length, special, padding);
        return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(ids, [1, ids.Length]));
    }

    private static string? Text(JsonElement node, string key) =>
        node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Format(JsonElement binding, string reference)
    {
        var format = Text(binding, "fileFormat") ?? Text(binding, "format");
        if (reference.StartsWith(ArtifactReference.Path, StringComparison.Ordinal))
        {
            if (!ArtifactReference.TryParse(reference, out var address) ||
                (!string.IsNullOrWhiteSpace(format) &&
                 !format.TrimStart('.').Equals(address.FileExtension, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid or inconsistent tensor artifact reference.");
            format = address.FileExtension;
        }
        else if (string.IsNullOrWhiteSpace(format))
            format = Path.GetExtension(new Uri(reference, UriKind.Absolute).AbsolutePath);
        return format.TrimStart('.').ToLowerInvariant();
    }
}
