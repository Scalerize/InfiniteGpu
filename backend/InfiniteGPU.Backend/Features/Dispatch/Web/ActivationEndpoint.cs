using System.Net;
using System.Net.WebSockets;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Backend.Features.Dispatch.Web;

internal static class ActivationEndpoint
{
    // Same secure socket, ticket header, bounded frames and WebRTC negotiation as cooperative stages.
    internal static async Task ConnectAsync(HttpContext context, ActivationBroker broker, DispatchStore store)
    {
        if (!context.WebSockets.IsWebSocketRequest || !context.Request.IsHttps &&
            (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address)))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var values = context.Request.Headers[ClusterProtocol.Header];
        if (values.Count != 1 || broker.Redeem(values[0]) is not { } seat ||
            await store.ActivationReadyAsync(seat.Worker, context.RequestAborted) != seat.Producer)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var timeout = TimeSpan.FromSeconds(broker.LifetimeSeconds);
        lifetime.CancelAfter(timeout);
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await using var channel = new SocketChannel(socket, timeout, PeerLink.SdpBytes);
        try { await broker.ConnectAsync(seat, channel, lifetime.Token); }
        catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or
            InvalidDataException or TimeoutException or System.Text.Json.JsonException)
        {
            // The producer falls back to the normal lease-bound storage path.
            socket.Abort();
        }
    }
}
