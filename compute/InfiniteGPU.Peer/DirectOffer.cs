using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Peer;

/// <summary>Native WebRTC offer for an authenticated out-of-band rendezvous.</summary>
public sealed class DirectOffer : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly DirectNegotiation.Connection _connection = new([], DirectPacket.Block, Timeout);

    public Task<string> CreateAsync(CancellationToken ct) => _connection.OfferAsync(Timeout, ct);

    public async Task<IMessageChannel> OpenAsync(string answer, CancellationToken ct)
    {
        if (!DirectPacket.ValidRegionDescription(answer)) throw new InvalidDataException("Invalid WebRTC answer.");
        _connection.Accept(answer);
        return await _connection.OpenAsync(Timeout, ct).ConfigureAwait(false);
    }

    public void Dispose() => _connection.Dispose();
}
