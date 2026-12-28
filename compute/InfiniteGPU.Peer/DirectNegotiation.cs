using DataChannelDotnet;
using DataChannelDotnet.Bindings;
using DataChannelDotnet.Data;
using DataChannelDotnet.Impl;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Compute.Cluster;

namespace InfiniteGPU.Peer;

/// <summary>Both participants must opt in. SDP travels only over the already authenticated rendezvous.</summary>
public static class DirectNegotiation
{
    private sealed record Description(string? Sdp);
    private sealed record Agreement(bool Connected);
    private const int SdpLimit = 65536;
    internal const string Label = DirectPacket.Label;

    public static async Task<IMessageChannel> NegotiateAsync(IMessageChannel channel, Guid job, int index, int target,
        bool direct, IReadOnlyList<string> stun, TimeSpan timeout, TimeSpan idle, int maximum, CancellationToken ct)
    {
        var hello = new PeerHello(ClusterProtocol.Version, index, job, direct);
        await channel.SendJsonAsync(MessageKind.Negotiate, hello, ct);
        var peer = (await channel.ReceiveAsync(1024, ct)).Read<PeerHello>(MessageKind.Negotiate);
        if (peer.TaskId != job || peer.Index != (index == 0 ? target : 0) || peer.Protocol != ClusterProtocol.Version)
            throw new InvalidDataException("Peer identity mismatch.");
        if (!hello.Direct || !peer.Direct) return channel;
        return await TryUpgradeAsync(channel, index == 0, stun, timeout, idle, maximum, ct);
    }

    public static async Task<IMessageChannel> TryUpgradeAsync(IMessageChannel relay, bool leader,
        IReadOnlyList<string> stun, TimeSpan timeout, TimeSpan operationTimeout, int maximum, CancellationToken ct)
    {
        if (stun.Count > 4 || stun.Any(uri => !uri.StartsWith("stun:", StringComparison.OrdinalIgnoreCase) ||
            uri.Length > 255 || uri.Any(char.IsWhiteSpace) || uri.Contains('@')) ||
            timeout.TotalSeconds is < 1 or > 45)
            throw new InvalidDataException("Invalid local STUN configuration.");

        Connection? connection = null;
        DirectChannel? active = null;
        try
        {
            // Complete each signaling exchange even when the host lacks a compatible native runtime or ICE path.
            string? local = null;
            if (leader)
            {
                try
                {
                    connection = new Connection(stun, maximum, operationTimeout);
                    local = await connection.OfferAsync(timeout, ct);
                }
                catch (Exception ex) when (MayFallBack(ex, ct)) { }
                await relay.SendJsonAsync(MessageKind.Candidate, new Description(local), ct);
            }
            var other = (await relay.ReceiveAsync(SdpLimit, ct)).Read<Description>(MessageKind.Candidate);
            if (!leader)
            {
                try
                {
                    if (Valid(other.Sdp))
                    {
                        connection = new Connection(stun, maximum, operationTimeout);
                        local = await connection.AnswerAsync(other.Sdp!, timeout, ct);
                    }
                }
                catch (Exception ex) when (MayFallBack(ex, ct)) { }
                await relay.SendJsonAsync(MessageKind.Candidate, new Description(local), ct);
            }
            try
            {
                if (connection != null && Valid(local) && Valid(other.Sdp))
                {
                    if (leader) connection.Accept(other.Sdp!);
                    active = await connection.OpenAsync(timeout, ct);
                }
            }
            catch (Exception ex) when (MayFallBack(ex, ct)) { }
            await relay.SendJsonAsync(MessageKind.Negotiate, new Agreement(active != null), ct);
            var peer = (await relay.ReceiveAsync(512, ct)).Read<Agreement>(MessageKind.Negotiate);
            if (!peer.Connected || active == null) return relay;

            await relay.SendAsync(MessageKind.Direct, default, ct);
            (await relay.ReceiveAsync(32, ct)).Ensure(MessageKind.Direct);
            await relay.DisposeAsync();
            connection = null; // Ownership of the native connection moves to the data channel.
            return active;
        }
        finally { connection?.Dispose(); }
    }

    private static bool MayFallBack(Exception error, CancellationToken ct) =>
        !ct.IsCancellationRequested && error is not OutOfMemoryException;

    internal static bool Valid(string? sdp) => DirectPacket.ValidDescription(sdp);

    internal sealed class Connection : IDisposable
    {
        private readonly IRtcPeerConnection _peer;
        private readonly TaskCompletionSource _gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<DirectChannel> _available = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _maximum;
        private readonly TimeSpan _timeout;
        private readonly PublicRegionRoute? _route;
        private DirectChannel? _transport;
        private int _closed;
        public Connection(IReadOnlyList<string> servers, int maximum, TimeSpan operationTimeout,
            PublicRegionRoute? route = null)
        {
            _maximum = maximum;
            _timeout = operationTimeout;
            _route = route;
            if (route != null && servers.Count != 0)
                throw new InvalidOperationException("Public-only transfers require host candidates.");
            var configuration = new RtcPeerConfiguration
            {
                IceServers = servers.ToArray(), EnableIceTcp = false, MaxMessageSize = DirectChannel.PacketLimit
            };
            if (route != null) configuration.BindAddress = route.BindAddress;
            _peer = new RtcPeerConnection(configuration);
            _peer.OnGatheringStateChange += (_, state) =>
            {
                if (state == rtcGatheringState.RTC_GATHERING_COMPLETE) _gathered.TrySetResult();
            };
            _peer.OnDataChannel += (_, data) => Attach(data);
            _peer.OnConnectionStateChange += (_, state) =>
            {
                if (state is rtcState.RTC_FAILED or rtcState.RTC_CLOSED)
                    _available.TrySetException(new IOException("A direct path could not be established."));
            };
        }

        public async Task<string> OfferAsync(TimeSpan timeout, CancellationToken ct, bool manual = false)
        {
            var data = _peer.CreateDataChannel(new RtcCreateDataChannelArgs
                { Label = Label, Negotiated = manual, ManualStream = manual, Stream = 0 });
            Attach(data);
            await _gathered.Task.WaitAsync(timeout, ct);
            return _peer.LocalDescription ?? throw new InvalidDataException("Local SDP unavailable.");
        }

        public async Task<string> AnswerAsync(string sdp, TimeSpan timeout, CancellationToken ct)
        {
            if (_route != null) sdp = _route.FilterOffer(sdp);
            _peer.SetRemoteDescription(new RtcDescription { Sdp = sdp, Type = RtcDescriptionType.Offer });
            await _gathered.Task.WaitAsync(timeout, ct);
            var answer = _peer.LocalDescription ?? throw new InvalidDataException("Local SDP unavailable.");
            return _route?.FilterAnswer(answer) ?? answer;
        }

        public void Accept(string sdp) => _peer.SetRemoteDescription(new RtcDescription { Sdp = sdp, Type = RtcDescriptionType.Answer });
        public async Task<DirectChannel> OpenAsync(TimeSpan timeout, CancellationToken ct)
        {
            var channel = await _available.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            if (_route != null && !_route.Matches(_peer.LocalAddress, _peer.RemoteAddress))
            {
                Dispose();
                throw new InvalidDataException("No permitted public route.");
            }
            return channel;
        }

        private void Attach(IRtcDataChannel data)
        {
            try
            {
                if (_transport != null || _closed != 0 || data.Label != Label)
                {
                    data.Dispose();
                    return;
                }
                var channel = new DirectChannel(data, Dispose, _maximum, _timeout);
                _transport = channel;
                data.OnOpen += _ => _available.TrySetResult(channel);
                if (data.IsOpen) _available.TrySetResult(channel);
            }
            catch (Exception ex) { _available.TrySetException(ex); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            _transport?.CloseNative();
            _peer.Dispose();
        }
    }
}
