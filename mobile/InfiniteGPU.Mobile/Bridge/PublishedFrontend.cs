using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed class PublishedFrontend
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
    })
    {
        BaseAddress = new Uri("https://salmon-island-06e155e0f.2.azurestaticapps.net/"),
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 16 * 1024 * 1024
    };

    private readonly ConcurrentDictionary<string, byte[]> _entry = new();
    public required string Html { get; init; }

    private static async Task<byte[]> Fetch(string path, string mime, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        var type = response.Content.Headers.ContentType?.MediaType;
        if (response.StatusCode != System.Net.HttpStatusCode.OK ||
            (type != mime && !(mime == "text/javascript" && type == "application/javascript")))
            throw new InvalidDataException();
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    public static async Task<PublishedFrontend?> LoadAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            var html = Encoding.UTF8.GetString(await Fetch("index.html", "text/html", timeout.Token).ConfigureAwait(false));
            if (!html.Contains("<head>") || !html.Contains("id=\"root\"")) return null;
            var files = Regex.Matches(html, """(?:src|href)="/assets/([a-zA-Z0-9_-]+\.(?:js|css))" """.TrimEnd())
                .Select(match => match.Groups[1].Value).Distinct().ToArray();
            if (files.Length > 20 || !files.Any(f => f.EndsWith(".js")) || !files.Any(f => f.EndsWith(".css"))) return null;
            var page = new PublishedFrontend { Html = html };
            await Task.WhenAll(files.Select(async name =>
            {
                var mime = name.EndsWith(".css") ? "text/css" : "text/javascript";
                page._entry[name] = await Fetch("assets/" + name, mime, timeout.Token).ConfigureAwait(false);
            })).ConfigureAwait(false);
            return page;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    // LocalClient validates the flat filename and MIME allowlist before dispatch.
    public Stream Open(string name, string mime) => new MemoryStream(
        _entry.TryGetValue(name, out var bytes) ? bytes :
            Fetch("assets/" + name, mime, CancellationToken.None).GetAwaiter().GetResult(), writable: false);
}
