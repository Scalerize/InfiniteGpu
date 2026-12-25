using System.Threading.Channels;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;

namespace InfiniteGPU.PeerTests;

/// <summary>Signalling stays in process. WebRTC connects two real native peers on
/// this machine without any STUN server or external service.</summary>
internal sealed class LocalPeers(IMessageChannel sender, IMessageChannel receiver) : IAsyncDisposable
{
    public IMessageChannel Sender { get; } = sender;
    public IMessageChannel Receiver { get; } = receiver;

    public static async Task<LocalPeers> ConnectAsync(CancellationToken ct, int frame = ActivationTransfer.FrameBytes)
    {
        var offers = Channel.CreateBounded<Message>(2);
        var answers = Channel.CreateBounded<Message>(2);
        await using var a = new Signal(answers.Reader, offers.Writer);
        await using var b = new Signal(offers.Reader, answers.Writer);
        var first = Connect(a, true);
        var second = Connect(b, false);
        try
        {
            var pair = await Task.WhenAll(first, second);
            if (!ActivationTransfer.IsDirect(pair[0]) || !ActivationTransfer.IsDirect(pair[1]))
                throw new IOException("Unable to establish a native local WebRTC connection.");
            return new(pair[0], pair[1]);
        }
        catch
        {
            if (first.IsCompletedSuccessfully) await (await first).DisposeAsync();
            if (second.IsCompletedSuccessfully) await (await second).DisposeAsync();
            throw;
        }

        Task<IMessageChannel> Connect(Signal link, bool offer) =>
            DirectNegotiation.TryUpgradeAsync(link, offer, [], TimeSpan.FromSeconds(8),
                TimeSpan.FromSeconds(8), frame, ct);
    }

    public async ValueTask DisposeAsync() =>
        await Task.WhenAll(Sender.DisposeAsync().AsTask(), Receiver.DisposeAsync().AsTask());

    internal sealed class Signal(ChannelReader<Message> incoming, ChannelWriter<Message> outgoing) : IMessageChannel
    {
        public long SentBytes { get; private set; }
        public long ReceivedBytes { get; private set; }

        public async ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            if (kind is not (MessageKind.Candidate or MessageKind.Negotiate or MessageKind.Direct))
                throw new InvalidDataException("A data frame escaped onto the signalling channel.");
            await outgoing.WriteAsync(new(kind, bytes.ToArray()), ct);
            SentBytes += bytes.Length;
        }

        public async ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
        {
            var result = await incoming.ReadAsync(ct);
            if (result.Body.Length > maxBytes) throw new InvalidDataException("Oversized signal.");
            ReceivedBytes += result.Body.Length;
            return result;
        }

        public ValueTask DisposeAsync()
        {
            outgoing.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
