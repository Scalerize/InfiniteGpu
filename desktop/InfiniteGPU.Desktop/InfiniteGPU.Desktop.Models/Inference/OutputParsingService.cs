using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.Desktop.Services;

public sealed class OutputParsingService(HttpClient http, ArtifactClient artifacts, TokenizerService tokenizer,
    ExecutionSettings settings, TransferMetrics? transfers = null)
{
    private const int InlineLimit = 64 * 1024;
    private const int ConcurrentUploads = 3;
    private const int SmallTensorBytes = 64 * 1024;
    private static readonly string DigestTemplate = new('0', 64);

    public async Task<List<object>> ProcessOutputsAsync(Guid taskId, Guid subtaskId, string? parametersJson,
        IReadOnlyList<OnnxInferenceOutput> rawOutputs, string authToken, CancellationToken cancellationToken,
        Action<string, string, byte[]>? retainOutput = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = ExtractOutputSettings(parametersJson);
        var outputs = rawOutputs.ToDictionary(o => o.Name, StringComparer.Ordinal);
        if (requested is null or { Count: 0 })
            requested = rawOutputs.Select(o => new OutputSettingPayload { TensorName = o.Name, PayloadType = "Binary" }).ToList();
        if (requested.Count == 0 || requested.Select(o => o.TensorName).Distinct(StringComparer.Ordinal).Count() != requested.Count ||
            requested.Any(o => !outputs.ContainsKey(o.TensorName)))
            throw new InvalidDataException("A requested result is missing or duplicated.");

        // Graph activations always use IGT. A large tensor can interrupt an
        // upload group, so check the entire result before issuing any PUT.
        if (requested.All(o => string.Equals(o.FileFormat, "igt", StringComparison.OrdinalIgnoreCase)) &&
            !TensorFileResult.FitsActivations(requested.Select(o => o.TensorName)))
            throw new InvalidDataException("Intermediate tensor references exceed the result message limit.");

        var results = new List<object>(requested.Count);
        int remaining = TensorFileResult.OutputBudget;
        while (results.Count < requested.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int first = results.Count;
            int end = first;
            while (end < requested.Count && CanOverlap(requested[end], outputs[requested[end].TensorName])) end++;
            if (end - first > 1)
            {
                // Every upload checks the exact canonical reference. Its SHA-256 field is
                // always 64 hex digits, so the complete byte budget is known before any PUT.
                for (int i = first; i < end; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = requested[i].TensorName, format = requested[i].FileFormat!;
                    var reference = ArtifactReference.Create(taskId, subtaskId, TaskUploadFileType.Output, name, format);
                    Reserve(TensorFileResult.Create(name, reference, DigestTemplate, nameof(InferencePayloadType.Binary), format));
                }

                // Parallel.ForAsync cancels siblings on failure and joins them before returning.
                // Preserve request order even when the last tensor finishes first.
                var batch = new object[end - first];
                var options = new ParallelOptions { MaxDegreeOfParallelism = ConcurrentUploads, CancellationToken = cancellationToken };
                await Parallel.ForAsync(first, end, options, async (i, ct) =>
                {
                    var entry = requested[i];
                    batch[i - first] = await ProcessOneAsync(taskId, subtaskId, entry, outputs[entry.TensorName],
                        0, authToken, ct, retainOutput).ConfigureAwait(false);
                }).ConfigureAwait(false);
                results.AddRange(batch);
                continue;
            }

            var target = requested[first];
            int allowance = Math.Min(InlineLimit, remaining / (requested.Count - first));
            var item = await ProcessOneAsync(taskId, subtaskId, target, outputs[target.TensorName], allowance,
                authToken, cancellationToken, retainOutput).ConfigureAwait(false);
            Reserve(item);
            results.Add(item);
        }
        return results;

        void Reserve(object item)
        {
            remaining -= JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
            if (remaining < 0)
                throw new InvalidDataException("Too many output descriptors for one result. Request fewer output tensors.");
        }
    }

    private static bool CanOverlap(OutputSettingPayload target, OnnxInferenceOutput output)
    {
        // Keep large transfers, variable-width data, and inline output decisions sequential.
        if (target.FileFormat is not ("igt" or "npy") || output.Data is null or string[] ||
            output.Dimensions is null || !Enum.TryParse<InferencePayloadType>(target.PayloadType, true, out var type) ||
            type != InferencePayloadType.Binary) return false;
        var raw = TensorCodec.Raw(output.Data, out int element);
        if (raw.Length >= SmallTensorBytes || (element == 16 && target.FileFormat == "npy")) return false;
        TensorCodec.Validate(element, output.Dimensions, raw.Length);
        return true;
    }

    private async Task<object> ProcessOneAsync(Guid taskId, Guid subtaskId, OutputSettingPayload target,
        OnnxInferenceOutput output, int allowance, string authToken, CancellationToken ct,
        Action<string, string, byte[]>? retainOutput)
    {
        string tensorName = target.TensorName;
        var format = target.FileFormat?.TrimStart('.').ToLowerInvariant();
        if (!Enum.TryParse<InferencePayloadType>(target.PayloadType, true, out var type) || !Enum.IsDefined(type))
            throw new InvalidDataException("Invalid output type.");
        if (format == "igt") type = InferencePayloadType.Binary;
        int maximum = checked(settings.MaxInputMiB * 1048576);
        string payloadType = type.ToString();

        if (type == InferencePayloadType.Json)
        {
            using var json = new JsonTensorContent(output, maximum, allowance, ct);
            if (json.InlinePayload is { } payload)
            {
                var inline = new { tensorName, payloadType, payload };
                if (JsonSerializer.SerializeToUtf8Bytes(inline).Length + 1 <= allowance) return inline;
            }
            return await SendAsync(json, "json", json.Digest).ConfigureAwait(false);
        }
        if (type == InferencePayloadType.Text)
        {
            var data = EncodeText(output.Data ?? throw new InvalidDataException("Missing token IDs."), maximum);
            if (data.Length <= allowance)
            {
                var inline = new { tensorName, payloadType, payload = Encoding.UTF8.GetString(data) };
                if (JsonSerializer.SerializeToUtf8Bytes(inline).Length + 1 <= allowance) return inline;
            }
            using var file = new ByteArrayContent(data);
            return await SendAsync(file, "txt", Convert.ToHexStringLower(SHA256.HashData(data))).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(format)) format = "npy";
        using var content = OutputContent(output, format, ct, out var digest, out var encoded);
        var result = await SendAsync(content, format, digest).ConfigureAwait(false);
        if (format == "npy" && encoded != null) retainOutput?.Invoke(tensorName, digest, encoded);
        return result;

        async Task<object> SendAsync(HttpContent body, string fileFormat, string sha256)
        {
            var fileUrl = await UploadAsync(taskId, subtaskId, tensorName, fileFormat, body, authToken, ct).ConfigureAwait(false);
            return TensorFileResult.Create(tensorName, fileUrl, sha256, payloadType, fileFormat);
        }
    }

    private HttpContent OutputContent(OnnxInferenceOutput output, string format, CancellationToken ct, out string digest,
        out byte[]? encoded)
    {
        encoded = null;
        if (format == "igt" && output.Data is not null && output.Dimensions is not null &&
            TensorCodec.Raw(output.Data, out _).Length >= 65536)
        {
            var content = new IgtContent(output.Data, output.Dimensions, checked(settings.MaxInputMiB * 1048576));
            digest = content.Digest;
            return content;
        }
        var bytes = Encode(output, format, ct);
        encoded = bytes;
        digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new ByteArrayContent(bytes);
    }

    private async Task<string> UploadAsync(Guid taskId, Guid subtaskId, string name, string extension, HttpContent content,
        string authToken, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(settings.TransferSeconds));
        var token = lifetime.Token;
        const TaskUploadFileType type = TaskUploadFileType.Output;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/tasks/upload-url");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
        request.Content = JsonContent.Create(new { taskId, subtaskId, inputName = name, fileExtension = extension, fileType = (int)type });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(32768, token).ConfigureAwait(false);
        var result = await response.Content.ReadFromJsonAsync<OutputUploadUrlResponse>(token).ConfigureAwait(false);
        if (result is null || !ArtifactReference.IsFor(result.BlobUri, taskId, subtaskId, type, name, extension) ||
            !Uri.TryCreate(result.UploadUri, UriKind.Absolute, out var address) || address.UserInfo.Length != 0 ||
            address.Fragment.Length != 0 || !artifacts.IsStorage(address))
            throw new InvalidDataException("Invalid output destination.");

        using var upload = new HttpRequestMessage(HttpMethod.Put, address);
        upload.Headers.Add("x-ms-blob-type", "BlockBlob");
        upload.Content = content;
        upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        using var uploaded = await http.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        uploaded.EnsureSuccessStatusCode();
        transfers?.Record(true, content.Headers.ContentLength ?? 0, System.Diagnostics.Stopwatch.GetElapsedTime(start));
        return result.BlobUri;
    }

    public List<OutputSettingPayload>? ExtractOutputSettings(string? parametersJson)
    {
        if (string.IsNullOrWhiteSpace(parametersJson)) return null;
        using var document = JsonDocument.Parse(parametersJson);
        if (!document.RootElement.TryGetProperty("inference", out var inference) || inference.ValueKind != JsonValueKind.Object ||
            !inference.TryGetProperty("outputs", out var outputs) || outputs.ValueKind == JsonValueKind.Null) return null;
        var settings = new List<OutputSettingPayload>();
        foreach (var node in outputs.EnumerateArray())
        {
            var fileFormat = node.TryGetProperty("fileFormat", out var format) || node.TryGetProperty("format", out format)
                ? format.GetString() : null;
            settings.Add(new OutputSettingPayload
            {
                TensorName = node.GetProperty("tensorName").GetString() ?? string.Empty,
                PayloadType = node.TryGetProperty("payloadType", out var type) ? type.ToString() :
                    string.IsNullOrWhiteSpace(fileFormat) ? "Json" : "Binary",
                FileFormat = fileFormat
            });
        }
        return settings;
    }

    private byte[] Encode(OnnxInferenceOutput output, string format, CancellationToken ct)
    {
        int maximum = checked(settings.MaxInputMiB * 1048576);
        if (output.Data is not { } data || output.Dimensions is not { } shape)
            throw new InvalidDataException("Missing tensor data.");
        return format switch
        {
            "igt" => TensorCodec.Encode(data, shape, maximum),
            "json" => JsonTensor.Encode(output, maximum, ct),
            "txt" => EncodeText(data, maximum),
            "npy" => NumpyTensor.Encode(data, shape, maximum),
            "npz" => Zip(NumpyTensor.Encode(data, shape, maximum), maximum, ct),
            "mp4" => MediaTensor.EncodeVideo(data, shape, maximum, ct),
            "png" or "jpg" or "jpeg" or "webp" or "bmp" or "tiff" or "tif" =>
                MediaTensor.Encode(data, shape, format, maximum, ct),
            _ => throw new NotSupportedException("Unsupported output format.")
        };
    }

    private static byte[] Zip(byte[] npy, int maximum, CancellationToken ct)
    {
        using var output = new LimitedBuffer(maximum);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        using (var file = zip.CreateEntry("arr_0.npy", CompressionLevel.Fastest).Open())
        {
            int offset = 0;
            while (offset < npy.Length)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(65536, npy.Length - offset);
                file.Write(npy, offset, count);
                offset += count;
            }
        }
        return output.ToArray();
    }

    private byte[] EncodeText(object data, int maximum)
    {
        if (data is not Array values || values.Length > maximum / sizeof(long)) throw TensorCodec.Oversize();
        long[] tokens = data switch
        {
            long[] a when a.GetType() == typeof(long[]) => a,
            int[] a when a.GetType() == typeof(int[]) => Array.ConvertAll(a, x => (long)x),
            float[] a => Array.ConvertAll(a, static x => TokenId(x)),
            double[] a => Array.ConvertAll(a, static x => TokenId(x)),
            _ => throw new InvalidDataException("Text output requires token IDs.")
        };
        if (Array.Exists(tokens, static id => id is < 0 or (> 101 and < 256) or >= 512))
            throw new InvalidDataException("Unknown token in the built-in vocabulary. Request model-specific token IDs as JSON or NPY.");
        var text = tokenizer.Decode(tokens, skipSpecialTokens: true);
        if (Encoding.UTF8.GetByteCount(text) > maximum) throw TensorCodec.Oversize();
        return Encoding.UTF8.GetBytes(text);

        static long TokenId(double value) => value is >= 0 and < 512 && Math.Truncate(value) == value
            ? (long)value : throw new InvalidDataException("Text output requires integer token IDs.");
    }

    public sealed class OutputSettingPayload
    {
        public string TensorName { get; init; } = string.Empty;
        public string PayloadType { get; init; } = "Json";
        public string? FileFormat { get; init; }
    }

    public sealed class OutputUploadUrlResponse
    {
        public string BlobUri { get; init; } = string.Empty;
        public string UploadUri { get; init; } = string.Empty;
        public DateTime ExpiresAtUtc { get; init; }
    }
}
