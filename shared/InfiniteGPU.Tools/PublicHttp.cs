using System.Net;
using System.Net.Sockets;

namespace InfiniteGPU.Tools;

/// <summary>Direct HTTPS only. Validate addresses inside ConnectCallback and connect to
/// the chosen literal. TLS verification continues to use the original host name.</summary>
internal static class PublicHttp
{
    internal const int MaximumResponse = 512 * 1024;
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectCallback = ConnectAsync,
        UseCookies = false,
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxResponseHeadersLength = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 4,
        ConnectTimeout = TimeSpan.FromSeconds(6),
        ActivityHeadersPropagator = null
    })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = MaximumResponse
    };

    internal static Uri Validate(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            !uri.IsWellFormedOriginalString() || uri.OriginalString.Length > 2048 || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || uri.OriginalString.Contains('\\') || uri.OriginalString.Contains('@') ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            IPAddress.TryParse(uri.IdnHost, out var address) && !Public(address))
            throw new ToolException("Use a public HTTPS address without credentials.");
        return uri;
    }

    private static readonly System.Net.IPNetwork[] Special =
    [
        ..new[] { "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
            "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
            "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
            "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20" }.Select(System.Net.IPNetwork.Parse)
    ];
    private static readonly System.Net.IPNetwork GlobalV6 = System.Net.IPNetwork.Parse("2000::/3");

    internal static bool Public(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 &&
            (!GlobalV6.Contains(address) || address.ScopeId != 0)) return false;
        foreach (var range in Special)
            if (range.Contains(address)) return false;
        return true;
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        _ = Validate(context.InitialRequestMessage.RequestUri!);
        var target = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(target.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(ip => !Public(ip))) throw new ToolException("Public addresses only.");
        foreach (var address in addresses.Take(8))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, target.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Could not reach this service.");
    }

    internal static void RequireSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new ToolException(response.StatusCode switch
            {
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "Access denied. Check the service credentials.",
                HttpStatusCode.TooManyRequests or HttpStatusCode.PaymentRequired => "Service quota reached. Try again later.",
                _ => "The service is unavailable."
            });
        if (response.Content.Headers.ContentLength > MaximumResponse)
            throw new ToolException("The response was too large.");
    }
}

public sealed class ToolException(string message, bool uncertain = false) : Exception(message)
{
    public bool Uncertain { get; } = uncertain;
}
