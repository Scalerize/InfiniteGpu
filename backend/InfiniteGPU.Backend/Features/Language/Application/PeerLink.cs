using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Backend.Features.Language.Application;

/// <summary>One receiver and one sender per direction. No queuing of tensor bodies on the app service.</summary>
internal sealed class PeerLink
{
    internal const int SocketHeader = RelayTraffic.SocketHeader;
    internal const int DirectHeader = 13;
    internal const int DirectPacket = 16384;
    internal static readonly int RequestBytes = RelayTraffic.RequestBytes;
    internal static readonly int ReplyBytes = RelayTraffic.ReplyBytes;
    internal const int SdpBytes = 65536;
    internal sealed record Traffic(bool Direct, int Exchanges, long ToWorker, long ToLeader,
        long SetupToWorker = 0, long SetupToLeader = 0);

    private sealed record Candidate([property: JsonRequired] string? Sdp);
    private sealed record Agreement([property: JsonRequired] bool Connected);
    private static readonly JsonSerializerOptions SignalJson = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 3, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true
    };
    private readonly TaskCompletionSource<IMessageChannel>[] _ends =
        [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _direct = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int[] _taken = new int[2];
    internal PeerLink() => Connected = Task.WhenAll(_ends[0].Task, _ends[1].Task);
    internal bool TryReserve(bool leader) => Interlocked.CompareExchange(ref _taken[leader ? 0 : 1], 1, 0) == 0;
    internal bool Established => _ends[0].Task.IsCompletedSuccessfully && _ends[1].Task.IsCompletedSuccessfully;
    internal Task Connected { get; }
    internal Task<bool> Negotiated => _direct.Task;
    internal Task Closed => _closed.Task;
    internal Traffic? Receipt { get; private set; }

    internal Task AttachDirectAsync(bool producer, IMessageChannel channel, Guid receiver, int seconds, CancellationToken ct) =>
        AttachAsync(producer, channel, receiver, 1, seconds, 0, static () => 0,
            static _ => throw new InvalidOperationException("Activations cannot be relayed."), null, ct);

    internal async Task AttachAsync(bool leader, IMessageChannel channel, Guid job, int target,
        int idleSeconds, long maximumCalls, Func<int> frameAllowance, Action<int> charge, Task? relayReady,
        CancellationToken ct)
    {
        if (!_ends[leader ? 0 : 1].TrySetResult(channel)) throw new InvalidOperationException("Duplicate link.");
        if (!leader)
        {
            await _ends[0].Task.WaitAsync(TimeSpan.FromSeconds(idleSeconds), ct);
            await _closed.Task.WaitAsync(ct);
            return;
        }

        try
        {
            var peer = await _ends[1].Task.WaitAsync(TimeSpan.FromSeconds(idleSeconds), ct);
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // One deadline for negotiation, including the native ICE exchange. A peer cannot
                // stretch startup by sending each small signaling frame just before its own timeout.
                handshake.CancelAfter(TimeSpan.FromSeconds(idleSeconds));
                if (await NegotiateAsync(channel, peer, job, target, handshake.Token))
                {
                    Receipt = new Traffic(true, 0, 0, 0);
                    _direct.TrySetResult(true);
                    return;
                }
            }

            _direct.TrySetResult(false);
            if (relayReady == null) return;
            await relayReady.WaitAsync(ct);
            // The wire protocol is ordered request/reply. Never start another request until this
            // response has been forwarded. Charge every relayed frame including its wire prefix.
            long setupWorker = peer.SentBytes, setupLeader = channel.SentBytes;
            int exchanges = 0;
            while (true)
            {
                var request = await channel.ReceiveAsync(frameAllowance(), ct);
                if (request.Kind == MessageKind.Finish)
                {
                    if (request.Body.Length != 0 || exchanges == 0) throw new InvalidDataException("Invalid end of stream.");
                    charge(SocketHeader);
                    await peer.SendAsync(MessageKind.Finish, default, ct);
                    Receipt = new Traffic(false, exchanges, peer.SentBytes, channel.SentBytes, setupWorker, setupLeader);
                    return;
                }
                if (request.Kind != MessageKind.Execute || request.Body.Length < RequestBytes || ++exchanges > maximumCalls)
                    throw new InvalidDataException("Invalid stage request.");
                charge(checked(request.Body.Length + SocketHeader));
                await peer.SendAsync(request.Kind, request.Body, ct);
                var response = await peer.ReceiveAsync(frameAllowance(), ct);
                if (response.Kind != MessageKind.Result || response.Body.Length < ReplyBytes)
                    throw new InvalidDataException("Invalid stage response.");
                charge(checked(response.Body.Length + SocketHeader));
                await channel.SendAsync(response.Kind, response.Body, ct);
            }
        }
        finally { _closed.TrySetResult(); }
    }

    // Only the native handshake may pass without consuming the tensor relay budget. Both sides
    // must opt in before a single bounded offer/answer, agreement and final empty acknowledgement.
    private static async Task<bool> NegotiateAsync(IMessageChannel leader, IMessageChannel peer,
        Guid job, int target, CancellationToken ct)
    {
        var hello = await ReadAsync<PeerHello>(leader, MessageKind.Negotiate, 1024, ct);
        var other = await ReadAsync<PeerHello>(peer, MessageKind.Negotiate, 1024, ct);
        if (hello.Data.Protocol != ClusterProtocol.Version || other.Data.Protocol != ClusterProtocol.Version ||
            hello.Data.TaskId != job || other.Data.TaskId != job || hello.Data.Index != 0 || other.Data.Index != target)
            throw new InvalidDataException("Unexpected peer identity.");
        await peer.SendAsync(MessageKind.Negotiate, hello.Body, ct);
        await leader.SendAsync(MessageKind.Negotiate, other.Body, ct);
        if (!hello.Data.Direct || !other.Data.Direct) return false;

        var offered = await ForwardCandidateAsync(leader, peer, ct);
        var answered = await ForwardCandidateAsync(peer, leader, ct);
        var first = await ReadAsync<Agreement>(leader, MessageKind.Negotiate, 512, ct);
        var second = await ReadAsync<Agreement>(peer, MessageKind.Negotiate, 512, ct);
        var upgrade = first.Data.Connected && second.Data.Connected;
        if (upgrade && !(offered && answered)) throw new InvalidDataException("Missing direct path negotiation.");
        await peer.SendAsync(MessageKind.Negotiate, first.Body, ct);
        await leader.SendAsync(MessageKind.Negotiate, second.Body, ct);
        if (!upgrade) return false;

        (await leader.ReceiveAsync(0, ct)).Ensure(MessageKind.Direct);
        (await peer.ReceiveAsync(0, ct)).Ensure(MessageKind.Direct);
        await peer.SendAsync(MessageKind.Direct, default, ct);
        await leader.SendAsync(MessageKind.Direct, default, ct);
        return true;
    }

    private static async Task<(T Data, byte[] Body)> ReadAsync<T>(IMessageChannel channel, MessageKind kind,
        int limit, CancellationToken ct) where T : class
    {
        var frame = await channel.ReceiveAsync(limit, ct);
        frame.Ensure(kind);
        return (JsonSerializer.Deserialize<T>(frame.Body, SignalJson)
            ?? throw new InvalidDataException("Invalid peer signal."), frame.Body);
    }

    private static async Task<bool> ForwardCandidateAsync(IMessageChannel source, IMessageChannel destination,
        CancellationToken ct)
    {
        var description = await ReadAsync<Candidate>(source, MessageKind.Candidate, SdpBytes, ct);
        var sdp = description.Data.Sdp;
        if (sdp != null)
        {
            if (sdp.Length is < 20 or > 32768 || !sdp.StartsWith("v=0", StringComparison.Ordinal) ||
                !sdp.Contains("a=fingerprint:sha-256 ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid data channel description.");
            int media = 0;
            foreach (var line in sdp.AsSpan().EnumerateLines())
            {
                if (line.Length > 1024) throw new InvalidDataException("Oversized data channel description.");
                if (!line.StartsWith("m=")) continue;
                if (!line.StartsWith("m=application ") || !line.Contains("UDP/DTLS/SCTP", StringComparison.Ordinal))
                    throw new InvalidDataException("Expected a data channel.");
                media++;
            }
            if (media != 1) throw new InvalidDataException("Expected one data channel.");
        }
        await destination.SendAsync(MessageKind.Candidate, description.Body, ct);
        return sdp != null;
    }
}
