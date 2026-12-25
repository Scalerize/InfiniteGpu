using System.Net.WebSockets;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Peer;

/// <summary>Open a private broker socket. Account credentials never leave the signed-in host.</summary>
public static class PeerSocket
{
    public static async Task<SocketChannel> ConnectAsync(Uri api, string path, string ticket, int frame,
        TimeSpan connect, TimeSpan idle, CancellationToken ct)
    {
        if (!api.IsAbsoluteUri || api.UserInfo.Length != 0 || api.Fragment.Length != 0 || api.Query.Length != 0 ||
            api.AbsolutePath != "/" || !(api.Scheme == "https" || api.Scheme == "http" && api.IsLoopback) ||
            ticket is not { Length: 64 } || !ticket.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("A secure API and scoped ticket are required.");

        var endpoint = new UriBuilder(api) { Path = path, Scheme = api.Scheme == "https" ? "wss" : "ws" }.Uri;
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader(ClusterProtocol.Header, ticket);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            socket.Options.KeepAliveTimeout = Timeout.InfiniteTimeSpan;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(connect);
            await socket.ConnectAsync(endpoint, timeout.Token);
            return new SocketChannel(socket, idle, frame);
        }
        catch { socket.Dispose(); throw; }
    }
}
