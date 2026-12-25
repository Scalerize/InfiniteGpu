using System.Net.WebSockets;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Language.Transformer;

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
        return await ConnectAsync(address, ticket, root, options, ct);
    }

    // Only the local coordinator can provide the leader's tokenizer. The peer protocol accepts
    // neither file names nor tokenizer commands, and the tokenizer stays on the private pipe.
    internal static async Task<int> ConnectAsync(Uri address, string ticket, string root, ComputeOptions options,
        CancellationToken ct, string? tokenizerDirectory = null, Action<IDecoderTokenizer>? ready = null)
    {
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
            await ServeAsync(channel, cache, options, ct, tokenizerDirectory, ready);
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
        CancellationToken ct, string? tokenizerDirectory = null, Action<IDecoderTokenizer>? ready = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Peer jobs require a Windows AppContainer.");
        long memory = options.MemoryCeilingMiB * 1048576L;
        var hello = new PeerHello(1, Environment.ProcessId, memory, options.FrameLimit, options.ChunkBytes, options.Threads);
        await channel.SendJsonAsync(MessageKind.Offer, hello, ct);
        var manifest = (await channel.ReceiveAsync(options.FrameLimit, ct)).Read<WeightManifest>(MessageKind.Assignment);
        manifest.Definition.Validate(memory);
        await using var worker = await DecoderSession.StartAsync(options, manifest.Definition, async (directory, token) =>
        {
            await StageTransfer.ReceiveAsync(channel, cache, manifest, directory, memory, options.ChunkBytes, token);
            return new(tokenizerDirectory);
        }, ct);
        if (worker.Tokenizer != null) ready?.Invoke(worker.Tokenizer);
        long loadedBytes = worker.PeakBytes;
        try
        {
            await ExecuteAsync(worker.Stage, worker.Initial.WorkingSet);
            var statistics = await worker.StatisticsAsync(ct);
            if (statistics.Accelerator != null)
                NodeApplication.Write(new { worker = worker.ProcessId, accelerator = statistics.Accelerator });
        }
        finally
        {
            // Local peer diagnostics use the sandbox job's allocation high-water mark, not the coordinator's RSS.
            if (!ct.IsCancellationRequested) worker.ReportMemory(loadedBytes);
        }

        async Task ExecuteAsync(Compute.Execution.IDecoderStage decoder, long resident)
        {
            await channel.SendJsonAsync(MessageKind.Ready,
                new PeerReady(Environment.ProcessId, resident, manifest.DistinctBytes), ct);
            while (!ct.IsCancellationRequested)
            {
                var frame = await channel.ReceiveAsync(options.FrameLimit, ct);
                if (frame.Kind == MessageKind.Finish) return;
                frame.Ensure(MessageKind.Execute);
                var request = DecoderCodec.ReadRequest(frame.Body, options.FrameLimit);
                var output = await decoder.RunAsync(request, ct);
                await DecoderCodec.SendReplyAsync(channel, output, 0, manifest.Definition.Workload.WeightBytes == 2, ct);
            }
        }
    }
}
