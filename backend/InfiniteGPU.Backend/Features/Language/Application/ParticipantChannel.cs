using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Backend.Features.Language.Application;

// PeerLink pumps both sockets from the leader's handler. Observe the actual failing endpoint
// before cancellation or a propagated exception closes the other half of the relay.
internal sealed class ParticipantChannel(IMessageChannel inner, Action disconnected) : IMessageChannel
{
    public long SentBytes => inner.SentBytes;
    public long ReceivedBytes => inner.ReceivedBytes;
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public async ValueTask SendAsync(MessageKind kind, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        try { await inner.SendAsync(kind, bytes, ct); }
        catch when (!ct.IsCancellationRequested) { disconnected(); throw; }
    }

    public async ValueTask<Message> ReceiveAsync(int maxBytes, CancellationToken ct)
    {
        try { return await inner.ReceiveAsync(maxBytes, ct); }
        catch when (!ct.IsCancellationRequested) { disconnected(); throw; }
    }
}
