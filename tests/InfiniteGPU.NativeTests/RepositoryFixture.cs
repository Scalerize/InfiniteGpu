using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

/// <summary>Exercise the real Hub reader against pinned offline files with full and partial HTTP reads.</summary>
internal sealed partial class RepositoryFixture : HttpMessageHandler
{
    private readonly Dictionary<string, FileInfo> _files;
    internal const string Repository = "local/fixture";
    internal const string Revision = "a41b1ee35317b0031d2836579eb816e01615aa32";
    private int _requests;

    internal RepositoryFixture(string root) : this(new Snapshot(Repository, Revision, root)) { }

    internal RepositoryFixture(Snapshot root, params Snapshot[] components)
    {
        _files = Register(root);
        foreach (var component in components) Register(component);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _requests);
        string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        if (request.Headers.Authorization != null || request.RequestUri.Host != "huggingface.co" ||
            request.RequestUri.Scheme != Uri.UriSchemeHttps || request.Method != HttpMethod.Get)
            throw new InvalidOperationException("Unexpected Hub request.");
        if (_manifests.TryGetValue(path, out var manifest))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(manifest) });
        if (!_blobs.TryGetValue(path, out var file))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        if (request.Headers.Range?.Ranges.Single() is not { From: long start, To: long end })
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(file.OpenRead()) });
        var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        if (start < 0 || end < start || end >= stream.Length)
        {
            stream.Dispose();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        }
        var content = new StreamContent(new FileSegment(stream, start, end - start + 1));
        content.Headers.ContentLength = end - start + 1;
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, stream.Length);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
    }
}
