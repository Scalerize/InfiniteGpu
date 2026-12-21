using System.Net.WebSockets;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;
using TorchSharp;

namespace InfiniteGPU.Node;

internal sealed record PeerHello(int ProtocolVersion, int ProcessId, long MaxMemory, int MaxFrame, int ChunkBytes, int Threads);
internal sealed record PeerReady(int ProcessId, long ResidentBytes, long LocalWeights);

/// <summary>Participates through an outbound, authenticated socket. No listener or remote command execution on a worker.</summary>
internal static class WorkerHost
{
    internal static async Task<int> JoinAsync(IConfiguration config, ComputeOptions options, CancellationToken ct)
    {
        if (!Uri.TryCreate(config["connect"], UriKind.Absolute, out var address) ||
            !(address.Scheme == "wss" || address is { Scheme: "ws", IsLoopback: true }) ||
            address.UserInfo.Length != 0 || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            throw new InvalidDataException("A secure WebSocket endpoint is required.");
        var ticket = await Console.In.ReadLineAsync(ct);
        if (ticket is not { Length: 64 } || !ticket.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("A one-time pairing ticket is required on standard input.");

        var root = config["cache"] ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InfiniteGPU", "Weights", "peer");
        using var cache = new TensorCache(root, options.WeightCacheMiB * 1048576L);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + ticket);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(options.ConnectTimeoutSeconds));
            await socket.ConnectAsync(address, connect.Token);
        }
        await using var channel = new SocketChannel(socket, TimeSpan.FromSeconds(options.OperationTimeoutSeconds), options.FrameLimit);
        try
        {
            await ServeAsync(channel, cache, options, options.ProjectionDevice == "cuda", ct);
            return 0;
        }
        catch
        {
            try { await channel.SendAsync(MessageKind.Error, default, ct); }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException) { }
            throw;
        }
    }

    internal static async Task ServeAsync(IMessageChannel channel, TensorCache cache, ComputeOptions options,
        bool cuda, CancellationToken ct)
    {
        long memory = options.MemoryCeilingMiB * 1048576L;
        var hello = new PeerHello(1, Environment.ProcessId, memory, options.FrameLimit, options.ChunkBytes, options.Threads);
        await channel.SendJsonAsync(MessageKind.Offer, hello, ct);
        var manifest = await StageTransfer.ReceiveAsync(channel, cache, memory, options.FrameLimit, options.ChunkBytes, ct);
        torch.set_num_threads(options.Threads);
        if (cuda && !torch.cuda.is_available()) throw new NotSupportedException("CUDA unavailable.");
        using var accelerator = ProjectionRuntime.Open(options, manifest.Definition.Config, manifest.Definition.Workload,
            manifest.Definition.PeakBytes);
        await using var stage = new DecoderStage(manifest.Definition, cache, memory, cuda ? torch.CUDA : torch.CPU, ct, accelerator?.Device);
        await channel.SendJsonAsync(MessageKind.Ready,
            new PeerReady(Environment.ProcessId, Environment.WorkingSet, manifest.DistinctBytes), ct);
        while (!ct.IsCancellationRequested)
        {
            var frame = await channel.ReceiveAsync(options.FrameLimit, ct);
            if (frame.Kind == MessageKind.Finish)
            {
                if (accelerator != null) NodeApplication.Write(new { worker = Environment.ProcessId, accelerator = accelerator.Usage });
                return;
            }
            frame.Ensure(MessageKind.Execute);
            var request = DecoderCodec.ReadRequest(frame.Body, options.FrameLimit);
            var output = await stage.RunAsync(request, ct);
            await DecoderCodec.SendReplyAsync(channel, output, 0, manifest.Definition.Workload.WeightBytes == 2, ct);
        }
    }
}
