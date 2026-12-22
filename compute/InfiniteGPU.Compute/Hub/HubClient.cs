using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("InfiniteGPU.HubTests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("InfiniteGPU.ExecutionTests")]

namespace InfiniteGPU.Compute.Hub;

public sealed partial record HubRevision(string Repository, string Commit, bool Sharded, DecoderConfig Config)
{
    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,95}/[a-zA-Z0-9][a-zA-Z0-9_.-]{0,95}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HubName();

    public static bool ValidName(string? repository) => repository is { Length: > 2 and <= 193 } &&
        HubName().IsMatch(repository) && !repository.Contains("..", StringComparison.Ordinal) &&
        !repository.Contains("--", StringComparison.Ordinal) && !repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase);
    public static bool ValidCommit(string? revision) => revision is { Length: 40 } && revision.All(char.IsAsciiHexDigit);
    public void Validate()
    {
        if (!ValidName(Repository) || !ValidCommit(Commit)) throw new InvalidDataException("A pinned public repository is required.");
        Config.Validate();
    }

    internal Uri File(string file)
    {
        Validate();
        if (file is not ("config.json" or "generation_config.json" or "tokenizer.json" or "model.safetensors.index.json") &&
            !SafeTensorArchive.IsShardName(file)) throw new InvalidDataException("Unsupported model file.");
        return new($"https://huggingface.co/{Repository}/resolve/{Commit}/{file}");
    }
}

public sealed record HubWeight(WeightSlice Slice, long FileBytes);
public sealed record HubTransfer(long AssignedBytes, long DownloadedBytes, int Tensors, int Requests, long ReusedBytes);
public sealed record HubManifest(HubRevision Revision, StageDefinition Stage, HubWeight[] Weights);

/// <summary>Anonymous, pinned, bounded reads from the model hub. A worker never follows a caller-selected URL.</summary>
public sealed partial class HubClient : IDisposable
{
    private readonly HttpClient _client;

    public HubClient() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
        MaxConnectionsPerServer = 8, ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxResponseHeadersLength = 64
    }) { }

    internal HubClient(HttpMessageHandler handler) =>
        _client = new(handler) { Timeout = TimeSpan.FromSeconds(60) };

    public async Task<HubRevision> ResolveAsync(string repository, string? revision, CancellationToken ct)
    {
        if (!HubRevision.ValidName(repository) || revision != null && !HubRevision.ValidCommit(revision))
            throw new ArgumentException("Use owner/model and an optional full revision.");
        var metadata = new Uri($"https://huggingface.co/api/models/{repository}/revision/{revision ?? "main"}");
        using var document = JsonDocument.Parse(await ReadFileAsync(metadata, 2 * 1024 * 1024, ct));
        var root = document.RootElement;
        string commit = root.GetProperty("sha").GetString() ?? string.Empty;
        if (!HubRevision.ValidCommit(commit) ||
            revision != null && !string.Equals(revision, commit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unpinned model revision.");
        var files = root.GetProperty("siblings").EnumerateArray().Select(e => e.GetProperty("rfilename").GetString())
            .ToHashSet(StringComparer.Ordinal);
        bool sharded = files.Contains("model.safetensors.index.json");
        if (!files.Contains("tokenizer.json") || !files.Contains("config.json") ||
            !sharded && !files.Contains("model.safetensors"))
            throw new NotSupportedException("A public tokenizer.json, config.json and SafeTensors are required.");
        var config = ReadFileAsync(new Uri($"https://huggingface.co/{repository}/resolve/{commit}/config.json"), 1048576, ct);
        if (!files.Contains("generation_config.json"))
            return new(repository, commit, sharded, DecoderConfig.Parse(await config));
        var generation = ReadFileAsync(new Uri($"https://huggingface.co/{repository}/resolve/{commit}/generation_config.json"),
            DecoderConfig.GenerationBytes, ct);
        await Task.WhenAll(config, generation);
        return new(repository, commit, sharded, DecoderConfig.Parse(await config).WithGenerationSettings(await generation));
    }

    public Task<byte[]> TokenizerAsync(HubRevision model, CancellationToken ct) =>
        ReadFileAsync(model.File("tokenizer.json"), 128 * 1024 * 1024, ct);

    public async Task<HubManifest> ReadManifestAsync(HubRevision model, StageDefinition stage, CancellationToken ct)
    {
        model.Validate();
        if (model.Config.Shape != stage.Config.Shape || stage.Config.ModelType != model.Config.ModelType)
            throw new InvalidDataException("Incompatible decoder configuration.");
        var expected = WeightLayout.ForStage(model.Config.Shape, stage.Layers, stage.Workload.ReturnToEmbedding).ToArray();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (model.Sharded)
        {
            using var index = JsonDocument.Parse(await ReadFileAsync(model.File("model.safetensors.index.json"),
                SafeTensorArchive.MaxHeaderBytes, ct));
            var map = index.RootElement.GetProperty("weight_map");
            foreach (var item in map.EnumerateObject())
            {
                var file = item.Value.GetString() ?? string.Empty;
                if (!SafeTensorArchive.IsShardName(file) || !files.TryAdd(item.Name, file))
                    throw new InvalidDataException("Invalid remote SafeTensors index.");
            }
        }
        else foreach (var shape in expected) files.Add(shape.Name, "model.safetensors");

        var tensors = new List<HubWeight>(expected.Length);
        var needed = expected.GroupBy(e => files.TryGetValue(e.Name, out var file) ? file :
            throw new InvalidDataException("Tensor missing from SafeTensors index."), StringComparer.Ordinal).ToArray();
        if (needed.Length > 8192) throw new InvalidDataException("Too many shards.");
        foreach (var group in needed)
        {
            var uri = model.File(group.Key);
            byte[] leading = new byte[8];
            long length = await ReadRangeAsync(uri, 0, leading, null, ct);
            var count = BinaryPrimitives.ReadInt64LittleEndian(leading);
            if (count is < 2 or > SafeTensorArchive.MaxHeaderBytes || count + 8 > length)
                throw new InvalidDataException("Invalid SafeTensors metadata size.");
            var bytes = GC.AllocateUninitializedArray<byte>((int)count);
            await ReadRangeAsync(uri, 8, bytes, length, ct);
            var entries = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
            SafeTensorArchive.ParseHeader(entries, group.Key, bytes, length);
            foreach (var shape in group)
            {
                if (!entries.TryGetValue(shape.Name, out var slice)) throw new InvalidDataException("Missing remote tensor.");
                slice.Validate(shape);
                tensors.Add(new(slice, length));
            }
        }
        return new(model, stage, tensors.OrderBy(t => t.Slice.File, StringComparer.Ordinal).ThenBy(t => t.Slice.Offset).ToArray());
    }

    private async Task<long> ReadRangeAsync(Uri address, long offset, Memory<byte> bytes, long? expectedSize,
        CancellationToken ct)
    {
        using var range = new RangeReader(this, address, offset, checked(offset + bytes.Length - 1), expectedSize, ct);
        while (!bytes.IsEmpty)
        {
            int count = await range.ReadAsync(bytes);
            bytes = bytes[count..];
        }
        return range.Size ?? throw new InvalidDataException("Missing total length.");
    }

    private async Task<byte[]> ReadFileAsync(Uri address, int limit, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await OpenAsync(address, null, ct);
                if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Oversized model metadata.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMinutes(3));
                await response.Content.LoadIntoBufferAsync(limit, deadline.Token);
                return await response.Content.ReadAsByteArrayAsync(ct);
            }
            catch (Exception ex) when (RetryDelay(ex, attempt, ct) is { } delay)
            {
                await Task.Delay(delay, ct);
            }
        }
    }

    private sealed class HubStatusException(HttpStatusCode status, TimeSpan? wait)
        : HttpRequestException($"Unable to retrieve a pinned model file (HTTP {(int)status}).", null, status)
    {
        internal TimeSpan? RetryAfter { get; } = wait;
    }

    private static TimeSpan? RetryDelay(Exception error, int attempt, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || attempt >= 4 || error is not
            (HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout } or IOException or OperationCanceledException))
            return null;
        var delay = TimeSpan.FromMilliseconds((300 << attempt) + Random.Shared.Next(0, 150));
        if (error is HubStatusException { RetryAfter: { } advertised } && advertised > delay)
            return advertised <= TimeSpan.FromSeconds(30) ? advertised : null;
        return delay;
    }

    /// <summary>
    /// A disconnected body resumes at the next unread byte of the immutable shard. The caller keeps
    /// its streaming hash and file open. The retry budget is shared by the entire requested range.
    /// </summary>
    internal sealed class RangeReader(HubClient client, Uri address, long start, long end, long? expectedSize,
        CancellationToken ct) : IDisposable
    {
        private HttpResponseMessage? _response;
        private Stream? _stream;
        private CancellationTokenSource? _idle;
        private int _failures;
        private long _next = start;
        internal int Requests { get; private set; }
        internal long? Size { get; private set; } = expectedSize;

        internal async ValueTask<int> ReadAsync(Memory<byte> buffer)
        {
            if (buffer.IsEmpty || buffer.Length > end - _next + 1)
                throw new InvalidDataException("Read outside the assigned weight range.");
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (_stream == null)
                    {
                        Requests++;
                        _response = await client.OpenAsync(address, new RangeHeaderValue(_next, end), ct);
                        var length = _response.Content.Headers.ContentRange!.Length;
                        if (length == null || length <= end || Size != null && length != Size)
                            throw new InvalidDataException("Remote shard size changed.");
                        Size = length;
                        _idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        _stream = await _response.Content.ReadAsStreamAsync(ct);
                    }
                    // ResponseHeadersRead stops the HTTP timeout at the first header. Bound inactivity,
                    // not the total duration of a download, even for gigabyte embedding matrices.
                    _idle!.CancelAfter(TimeSpan.FromSeconds(45));
                    int count = await _stream.ReadAsync(buffer, _idle.Token);
                    _idle.CancelAfter(Timeout.Infinite);
                    if (count == 0) throw new EndOfStreamException("Truncated remote tensor.");
                    _next += count;
                    return count;
                }
                catch (Exception ex) when (RetryDelay(ex, _failures, ct) is { } delay)
                {
                    _failures++;
                    Reset();
                    await Task.Delay(delay, ct);
                }
            }
        }

        private void Reset()
        {
            _response?.Dispose();
            _response = null;
            _stream = null;
            _idle?.Dispose();
            _idle = null;
        }

        public void Dispose() => Reset();
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri address, RangeHeaderValue? range, CancellationToken ct)
    {
        for (int redirect = 0; redirect <= 4; redirect++)
        {
            var host = address.IdnHost;
            if (address.Scheme != "https" || !address.IsDefaultPort || address.UserInfo.Length != 0 ||
                address.Fragment.Length != 0 || !(host == "huggingface.co" ||
                host.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Unexpected model host.");
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("InfiniteGPU/2.0");
            request.Headers.Range = range;
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                response.Dispose();
                address = new Uri(address, location);
                continue;
            }
            if (range == null && response.StatusCode == HttpStatusCode.OK) return response;
            if (range != null && response.StatusCode == HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentEncoding.Count == 0 &&
                response.Content.Headers.ContentRange is { Unit: "bytes", HasLength: true } actual &&
                actual.From == range.Ranges.First().From && actual.To == range.Ranges.First().To &&
                (response.Content.Headers.ContentLength == null || response.Content.Headers.ContentLength == actual.To - actual.From + 1))
                return response;
            var status = response.StatusCode;
            var retry = response.Headers.RetryAfter;
            var wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
            response.Dispose();
            throw new HubStatusException(status, wait);
        }
        throw new InvalidDataException("Too many model redirects.");
    }

    public void Dispose() => _client.Dispose();
}
