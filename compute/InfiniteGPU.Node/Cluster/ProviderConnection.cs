using System.Net.WebSockets;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

/// <summary>Credentials on the private input pipe are valid for one slot on one job only.</summary>
internal sealed partial class ProviderConnection(PeerIdentity identity, ComputeOptions options) : IDisposable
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

    internal async Task LoadDatasetAsync(IMessageChannel control, WorkerAssignment self, IDecoderTokenizer tokenizer,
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
        IAdapterChannel stage, CancellationToken ct)
    {
        await control.SendAsync(MessageKind.GetCheckpoint, default, ct);
        var manifest = (await control.ReceiveAsync(ClusterProtocol.ControlBytes, ct))
            .Read<TrainingCheckpointSource>(MessageKind.Checkpoint);
        if (manifest.Version <= 0 || manifest.Parts.Count is < 1 || manifest.Parts.Count > self.Definition.Layers.Count)
            throw new InvalidDataException("Incomplete checkpoint metadata.");
        await stage.RestoreAsync(manifest.Version, (destination, token) =>
            AdapterArchive.DownloadToAsync(self.Definition, manifest.Parts, _blob, ValidateStorage, destination, token), ct);
        return manifest.Version;
    }

    internal async Task<AdapterDigests> UploadAsync(IMessageChannel control, IAdapterChannel stage,
        int version, long size, CancellationToken ct)
    {
        await control.SendAsync(MessageKind.SaveAdapter, default, ct);
        var target = (await control.ReceiveAsync(16384, ct)).Read<UploadTarget>(MessageKind.Upload);
        using var request = new HttpRequestMessage(HttpMethod.Put, ValidateStorage(target.UploadUri));
        request.Headers.Add("x-ms-blob-type", "BlockBlob");
        var payload = new AdapterContent(stage, version, size, ct);
        request.Content = payload;
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await _blob.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return payload.Digests ?? throw new InvalidDataException("Missing adapter receipt.");
    }

    private sealed class AdapterContent(IAdapterChannel stage, int version, long size, CancellationToken ct) : HttpContent
    {
        internal AdapterDigests? Digests { get; private set; }

        protected override bool TryComputeLength(out long length)
        {
            length = size;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            SerializeToStreamAsync(stream, context, ct);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context,
            CancellationToken cancellationToken) => Digests = await stage.SaveAsync(version, stream, cancellationToken);
    }

    public void Dispose() => _blob.Dispose();
}
