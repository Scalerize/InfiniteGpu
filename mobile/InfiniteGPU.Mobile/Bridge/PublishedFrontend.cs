using System.Net;
using System.Text;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed class PublishedFrontend(HttpClient client)
{
    internal static readonly PublishedFrontend Live = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        BaseAddress = new Uri("https://salmon-island-06e155e0f.2.azurestaticapps.net/"),
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 16 * 1024 * 1024
    });

    internal async Task<string?> PageAsync()
    {
        var bytes = await FetchAsync("index.html", "text/html").ConfigureAwait(false);
        if (bytes == null) return null;
        var html = Encoding.UTF8.GetString(bytes);
        return html.Contains("<head>", StringComparison.Ordinal) &&
            html.Contains("id=\"root\"", StringComparison.Ordinal) ? html : null;
    }

    internal async Task<Stream?> AssetAsync(string name, string mime)
    {
        var bytes = await FetchAsync("assets/" + name, mime).ConfigureAwait(false);
        return bytes == null ? null : new MemoryStream(bytes, writable: false);
    }

    private async Task<byte[]?> FetchAsync(string path, string mime)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
        try
        {
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (response.StatusCode != HttpStatusCode.OK ||
                (type != mime && !(mime == "text/javascript" && type == "application/javascript"))) return null;
            return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return null;
        }
    }
}
