using System.Net;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed class LocalHttp(int apiPort, int storagePort, bool provider = false) : DelegatingHandler(
    new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
{
    private long _received, _sent, _reads, _writes;
    public long Received => Interlocked.Read(ref _received);
    public long Sent => Interlocked.Read(ref _sent);
    internal long Reads => Interlocked.Read(ref _reads);
    internal long Writes => Interlocked.Read(ref _writes);

    // Record payload sizes only. A 206 starting at zero represents one
    // logical read, even if a long NPY header needs a second range.
    internal readonly record struct NumpyReads(
        long LogicalBytes, long Bytes, long Files, long Gets, long Ranges, long PrefixBytes);

    private readonly object _gate = new();
    private NumpyReads _numpy;

    internal NumpyReads TakeNumpyReads()
    {
        lock (_gate)
        {
            var snapshot = _numpy;
            _numpy = default;
            return snapshot;
        }
    }

    private void ObserveNumpy(HttpRequestMessage request, HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        var length = headers.ContentLength ?? throw new InvalidDataException("Missing NPY byte count.");
        bool partial = response.StatusCode == HttpStatusCode.PartialContent;
        var range = headers.ContentRange;
        bool first = partial && range?.From == 0;
        if (partial && (range is not { Length: > 0, From: >= 0 } ||
            request.Headers.Range == null || request.Headers.IfMatch.Count != (first ? 0 : 1)))
            throw new InvalidDataException("Unversioned input range.");
        long logical = first ? range!.Length!.Value : partial ? 0 : length;
        lock (_gate)
            _numpy = new(_numpy.LogicalBytes + logical, _numpy.Bytes + length,
                _numpy.Files + (logical > 0 ? 1 : 0), _numpy.Gets + 1,
                _numpy.Ranges + (partial ? 1 : 0), _numpy.PrefixBytes + (first ? length : 0));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri is not { IsLoopback: true, Host: "127.0.0.1", Scheme: "http" } ||
            uri.Port != apiPort && uri.Port != storagePort ||
            uri.Port == storagePort && request.Headers.Authorization?.Scheme == "Bearer")
            throw new InvalidOperationException("Refusing an unexpected test listener or token recipient.");
        if (provider && uri.Port == storagePort)
            ComputeLeaseProbe.VerifyDataExtension(Path.GetExtension(uri.AbsolutePath).TrimStart('.'));
        var result = await base.SendAsync(request, ct);
        if (uri.Port == storagePort && result.IsSuccessStatusCode)
        {
            if (request.Method == HttpMethod.Get)
            {
                Interlocked.Add(ref _received, result.Content.Headers.ContentLength ?? 0);
                Interlocked.Increment(ref _reads);
                if (provider && uri.AbsolutePath.EndsWith(".npy", StringComparison.OrdinalIgnoreCase))
                    ObserveNumpy(request, result);
            }
            if (request.Method == HttpMethod.Put)
            {
                Interlocked.Add(ref _sent, request.Content?.Headers.ContentLength ?? 0);
                Interlocked.Increment(ref _writes);
            }
        }
        if (uri.Port == apiPort && !result.IsSuccessStatusCode &&
            result.StatusCode is not HttpStatusCode.Redirect and not HttpStatusCode.TemporaryRedirect)
            Console.Error.WriteLine($"Local {request.Method} {uri.AbsolutePath} returned {(int)result.StatusCode}.");
        return result;
    }
}
