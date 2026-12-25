using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

/// <summary>Serve only the known metadata prefix over loopback. A request for even one payload
/// byte fails the inspection. The remote file length comes from the immutable Hub manifest.</summary>
internal static class GgufHttpProbe
{
    internal static async Task RunAsync(string prefix, long length, int delayMs)
    {
        var data = await File.ReadAllBytesAsync(prefix);
        if (length <= data.Length) throw new ArgumentException("Supply only the GGUF metadata prefix.");
        string revision = new('d', 40);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            sha = revision, siblings = new[] { new { rfilename = "fixture.gguf", size = length } }
        });
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        var endpoint = new Uri($"http://127.0.0.1:{port}/");
        using var server = new HttpListener();
        server.Prefixes.Add(endpoint.ToString());
        server.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var reads = new List<(long Start, long End)>();
        int redirects = 0;
        var requests = ServeAsync(stop.Token);
        try
        {
            using var hub = new HubClient(new LocalRequests(endpoint));
            var start = Stopwatch.GetTimestamp();
            var bundle = await hub.InspectAsync("local/fixture", revision, stop.Token);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var model = bundle.Decoder ?? throw new InvalidDataException("No decoder.");
            if (model.Gguf is not { } src || src.DataOffset != data.Length || src.Bytes != length ||
                reads.Any(r => r.End >= src.DataOffset))
                throw new InvalidDataException("Inspection read tensor data or returned a different header.");
            Console.WriteLine($"PASS {reads.Count} HTTP ranges, {redirects} redirects, {reads.Sum(r => r.End - r.Start + 1)} bytes, " +
                $"metadata ends {src.DataOffset}, directory starts {src.TableOffset}, tokenizer {model.VocabularyBytes}, " +
                $"{elapsed:F0} ms including {delayMs} ms/request.");
            Console.WriteLine(string.Join(" ", reads.Select(r => $"{r.Start}+{r.End - r.Start + 1}")));
            reads.Clear();
            if (model.Config.NumHiddenLayers > 1)
            {
                var stage = new StageDefinition(model.Config, new Workload(8, 8), new(1, 1));
                var follower = await hub.ReadManifestAsync(model, stage, stop.Token);
                if (follower.Weights.Length < 1 || reads.Count != 1 || reads[0] != (src.TableOffset, src.DataOffset - 1))
                    throw new InvalidDataException("Follower read outside the directory.");
                Console.WriteLine($"PASS follower fetched only {src.DataOffset - src.TableOffset} directory bytes.");
            }
        }
        finally
        {
            stop.Cancel();
            server.Stop();
            try { await requests; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task ServeAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var context = await server.GetContextAsync().WaitAsync(ct);
                using var response = context.Response;
                await Task.Delay(delayMs, ct);
                if (context.Request.Url!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
                {
                    response.ContentType = "application/json";
                    response.ContentLength64 = manifest.Length;
                    await response.OutputStream.WriteAsync(manifest, ct);
                    continue;
                }
                if (context.Request.Url.AbsolutePath.Contains("/resolve/", StringComparison.Ordinal))
                {
                    redirects++;
                    response.Redirect("https://cdn.hf.co/fixture.gguf");
                    continue;
                }
                var header = context.Request.Headers["Range"];
                if (!RangeHeaderValue.TryParse(header, out var value) || value.Ranges.Single() is not
                    { From: { } first, To: { } last } || first < 0 || last >= data.Length || first > last)
                {
                    response.StatusCode = 416;
                    throw new InvalidDataException("Request exceeded the GGUF metadata boundary.");
                }
                reads.Add((first, last));
                response.StatusCode = 206;
                response.AddHeader("Content-Range", new ContentRangeHeaderValue(first, last, length).ToString());
                response.ContentLength64 = last - first + 1;
                await response.OutputStream.WriteAsync(data.AsMemory((int)first, (int)response.ContentLength64), ct);
            }
        }
    }

    private sealed class LocalRequests(Uri endpoint) : DelegatingHandler(
        new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var incoming = request.RequestUri!;
            if (incoming.IdnHost is not ("huggingface.co" or "cdn.hf.co"))
                throw new InvalidDataException("Unexpected test host.");
            request.RequestUri = new Uri(endpoint, incoming.PathAndQuery);
            try { return await base.SendAsync(request, ct); }
            finally { request.RequestUri = incoming; }
        }
    }
}
