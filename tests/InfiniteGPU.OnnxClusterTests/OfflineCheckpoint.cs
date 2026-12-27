using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Serve one pinned fixture and count any read intersecting a parameter's data.</summary>
internal sealed class OfflineCheckpoint(string repository, string revision, byte[] config,
    string weightName, byte[] weights, (long First, long Bytes)[] regions, int onnxBytes = 0) : HttpMessageHandler
{
    private long _payload;
    private int _ranges;
    internal long PayloadBytes => Interlocked.Read(ref _payload);
    internal int Ranges => Volatile.Read(ref _ranges);

    internal static byte[] Read(string path, int maxLength, string? hash = null)
    {
        using var input = File.OpenRead(path);
        if (input.Length <= 0 || input.Length > maxLength) throw new InvalidDataException("Unexpected fixture size.");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        if (hash != null && Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash)
            throw new InvalidDataException("The public checkpoint has changed.");
        return bytes;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Get || request.RequestUri is not { Scheme: "https", Host: "huggingface.co" } uri)
            throw new InvalidDataException("This test never contacts a network.");
        string prefix = $"/{repository}/resolve/{revision}/";
        string path = uri.AbsolutePath;
        if (path == $"/api/models/{repository}/revision/{revision}")
        {
            var siblings = new List<object>
            {
                new { rfilename = "config.json", size = config.Length },
                new { rfilename = weightName, size = weights.Length }
            };
            if (onnxBytes > 0) siblings.Add(new { rfilename = "onnx/model.onnx", size = onnxBytes });
            return Plain(JsonSerializer.SerializeToUtf8Bytes(new
                { id = repository, sha = revision, library_name = "transformers", siblings }));
        }
        if (path == prefix + "config.json") return Plain(config);
        if (path != prefix + weightName ||
            request.Headers.Range?.Ranges.Single() is not { From: long start, To: long end } ||
            start < 0 || start > end || end >= weights.Length)
            throw new InvalidDataException("Only bounded, pinned checkpoint ranges are permitted.");
        int count = checked((int)(end - start + 1));
        foreach (var (first, length) in regions)
            Interlocked.Add(ref _payload, Math.Max(0, Math.Min(end + 1, first + length) - Math.Max(start, first)));
        Interlocked.Increment(ref _ranges);
        var content = new ByteArrayContent(weights, checked((int)start), count);
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, weights.Length);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });

        static Task<HttpResponseMessage> Plain(byte[] value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(value) });
    }
}
