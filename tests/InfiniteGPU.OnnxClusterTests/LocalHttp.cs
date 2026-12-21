using System.Net;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed class LocalHttp(int apiPort, int storagePort) : DelegatingHandler(
    new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
{
    private long _received, _sent;
    public long Received => Interlocked.Read(ref _received);
    public long Sent => Interlocked.Read(ref _sent);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri is not { IsLoopback: true, Host: "127.0.0.1", Scheme: "http" } ||
            uri.Port != apiPort && uri.Port != storagePort ||
            uri.Port == storagePort && request.Headers.Authorization?.Scheme == "Bearer")
            throw new InvalidOperationException("Refusing an unexpected test listener or token recipient.");
        var result = await base.SendAsync(request, ct);
        if (uri.Port == storagePort && result.IsSuccessStatusCode)
        {
            if (request.Method == HttpMethod.Get)
                Interlocked.Add(ref _received, result.Content.Headers.ContentLength ?? 0);
            if (request.Method == HttpMethod.Put)
                Interlocked.Add(ref _sent, request.Content?.Headers.ContentLength ?? 0);
        }
        if (uri.Port == apiPort && !result.IsSuccessStatusCode &&
            result.StatusCode is not HttpStatusCode.Redirect and not HttpStatusCode.TemporaryRedirect)
            Console.Error.WriteLine($"Local {request.Method} {uri.AbsolutePath} returned {(int)result.StatusCode}.");
        return result;
    }
}
