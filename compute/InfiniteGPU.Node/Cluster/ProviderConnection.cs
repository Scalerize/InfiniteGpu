using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

/// <summary>Credentials on the private input pipe are valid for one slot on one job only.</summary>
internal sealed class ProviderConnection(PeerIdentity identity, ComputeOptions options) : IDisposable
{
    private readonly HttpClient _blob = new(new SocketsHttpHandler { AllowAutoRedirect = false,
        UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(options.ConnectTimeoutSeconds) })
        { Timeout = TimeSpan.FromMinutes(15) };

    public static async Task<ProviderConnection> OpenAsync(ComputeOptions options, CancellationToken ct)
    {
        var line = await Console.In.ReadLineAsync(ct);
        var identity = line is { Length: > 0 and <= 4096 }
            ? JsonSerializer.Deserialize<PeerIdentity>(line, NodeApplication.Protocol) : null;
        if (identity?.Ticket is not { Length: 64 } || !identity.Ticket.All(char.IsAsciiHexDigit) ||
            identity.Api is not { IsAbsoluteUri: true } api || api.AbsolutePath != "/" || api.Query.Length != 0 ||
            api.UserInfo.Length != 0 || api.Fragment.Length != 0 ||
            !(api.Scheme == "https" || api.Scheme == "http" && api.IsLoopback))
            throw new InvalidDataException("A secure API and scoped ticket are required.");
        return new ProviderConnection(identity, options);
    }

    private async Task<SocketChannel> ConnectAsync(string path, int frame, int idleSeconds, CancellationToken ct)
    {
        var endpoint = new UriBuilder(identity.Api) { Path = path, Scheme = identity.Api.Scheme == "https" ? "wss" : "ws" }.Uri;
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader(ClusterProtocol.Header, identity.Ticket);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            // Staging weights and running a kernel can occupy minutes without a pending read.
            // Keep the connection alive with unsolicited PONGs. Stage and work deadlines still apply.
            socket.Options.KeepAliveTimeout = Timeout.InfiniteTimeSpan;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.ConnectTimeoutSeconds));
            await socket.ConnectAsync(endpoint, timeout.Token);
            return new SocketChannel(socket, TimeSpan.FromSeconds(idleSeconds), frame);
        }
        catch { socket.Dispose(); throw; }
    }

    internal Task<SocketChannel> ControlAsync(CancellationToken ct) =>
        ConnectAsync(ClusterProtocol.Session, ClusterProtocol.ControlBytes, 86400, ct);

    internal async Task<IMessageChannel> LinkAsync(WorkerAssignment self, int target, CancellationToken ct)
    {
        var channel = await ConnectAsync(ClusterProtocol.Link + target, self.Job.FrameLimit, self.IdleSeconds, ct);
        try
        {
            var hello = new InfiniteGPU.Compute.Cluster.PeerHello(ClusterProtocol.Version, self.Index, self.Job.TaskId, options.DirectConnections);
            await channel.SendJsonAsync(MessageKind.Negotiate, hello, ct);
            var peer = (await channel.ReceiveAsync(1024, ct)).Read<InfiniteGPU.Compute.Cluster.PeerHello>(MessageKind.Negotiate);
            if (peer.TaskId != self.Job.TaskId || peer.Index != (self.Index == 0 ? target : 0) || peer.Protocol != ClusterProtocol.Version)
                throw new InvalidDataException("Peer identity mismatch.");
            if (!hello.Direct || !peer.Direct) return channel;
            return await DirectNegotiation.TryUpgradeAsync(channel, self.Index == 0, options.StunServers,
                TimeSpan.FromSeconds(options.NegotiationSeconds), TimeSpan.FromSeconds(self.IdleSeconds),
                self.Job.FrameLimit, ct);
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
    }

    private Uri ValidateStorage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.UserInfo.Length > 0 || address.Fragment.Length > 0 ||
            !(address.Scheme == "https" && address.IsDefaultPort && address.IdnHost.Equals(options.StorageHost,
                StringComparison.OrdinalIgnoreCase) || identity.Api.IsLoopback && address.IsLoopback && address.Scheme == "http" &&
                address.AbsolutePath.StartsWith("/devstoreaccount1/", StringComparison.Ordinal)))
            throw new InvalidDataException("Unexpected checkpoint storage host.");
        return address;
    }

    internal async Task LoadDatasetAsync(IMessageChannel control, WorkerAssignment self, DecoderTokenizer tokenizer,
        TrainingCorpus corpus, CancellationToken ct)
    {
        await control.SendAsync(MessageKind.GetDataset, default, ct);
        var source = (await control.ReceiveAsync(8192, ct)).Read<DatasetSource>(MessageKind.Dataset);
        if (source.Sha256 is not { Length: 64 } || !source.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid dataset digest.");
        using var response = await _blob.GetAsync(ValidateStorage(source.Url), HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength != self.Job.DatasetBytes)
            throw new InvalidDataException("Invalid training file size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await corpus.StreamAsync(stream, source.Sha256, tokenizer, ct);
    }

    public async Task<int> RestoreAsync(IMessageChannel control, WorkerAssignment self,
        MeasuredStage stage, CancellationToken ct)
    {
        await control.SendAsync(MessageKind.GetCheckpoint, default, ct);
        var manifest = (await control.ReceiveAsync(ClusterProtocol.ControlBytes, ct))
            .Read<TrainingCheckpointSource>(MessageKind.Checkpoint);
        if (manifest.Version <= 0 || manifest.Parts.Count is < 1 or > 256)
            throw new InvalidDataException("Incomplete checkpoint metadata.");
        var chunks = new List<byte[]>();
        long remaining = options.MemoryCeilingMiB * 1048576L / 4;
        foreach (var part in manifest.Parts)
        {
            using var response = await _blob.GetAsync(ValidateStorage(part.Url), HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is not > 0 || response.Content.Headers.ContentLength > remaining)
                throw new InvalidDataException("Oversized checkpoint part.");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            remaining -= bytes.Length;
            if (Convert.ToHexString(SHA256.HashData(bytes)) != part.Sha256)
                throw new InvalidDataException("Checkpoint integrity check failed.");
            chunks.Add(bytes);
        }
        byte[] selected = AdapterArchive.Select(self.Definition, chunks);
        await stage.RestoreAsync(manifest.Version, selected, ct);
        return manifest.Version;
    }

    internal async Task<string> UploadAsync(IMessageChannel control, byte[] snapshot, CancellationToken ct)
    {
        await control.SendAsync(MessageKind.SaveAdapter, default, ct);
        var target = (await control.ReceiveAsync(16384, ct)).Read<UploadTarget>(MessageKind.Upload);
        using var request = new HttpRequestMessage(HttpMethod.Put, ValidateStorage(target.UploadUri));
        request.Headers.Add("x-ms-blob-type", "BlockBlob");
        request.Content = new ByteArrayContent(snapshot);
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await _blob.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return Convert.ToHexString(SHA256.HashData(snapshot));
    }

    public void Dispose() => _blob.Dispose();
}
