using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Node;

/// <summary>Transport for an isolated local worker only. Network peers cannot request weights.</summary>
internal interface IAdapterChannel
{
    Task RestoreAsync(int version, Func<Stream, CancellationToken, Task> fill, CancellationToken ct);
    Task<AdapterDigests> SaveAsync(int version, Stream destination, CancellationToken ct);
}

internal sealed partial class DecoderSession : IAdapterChannel
{
    public Task RestoreAsync(int version, Func<Stream, CancellationToken, Task> fill, CancellationToken ct) =>
        TransferAsync(MessageKind.GetCheckpoint, version, fill, ct);

    public async Task<AdapterDigests> SaveAsync(int version, Stream destination, CancellationToken ct)
    {
        var layout = new AdapterCheckpoint(Stage.Definition);
        AdapterDigests? digests = null;
        await TransferAsync(MessageKind.SaveAdapter, version, async (source, token) =>
            digests = await layout.TransferAsync(source, destination, token), ct);
        return digests ?? throw new InvalidDataException("Incomplete adapter transfer.");
    }

    private async Task TransferAsync(MessageKind kind, int version, Func<Stream, CancellationToken, Task> transfer,
        CancellationToken ct)
    {
        await _channel.Order.WaitAsync(ct);
        try
        {
            await _channel.SendJsonAsync(kind, version, ct);
            await transfer(kind == MessageKind.GetCheckpoint ? _channel.Output : _channel.Input, ct);
            if (kind == MessageKind.GetCheckpoint) await _channel.Output.FlushAsync(ct);
            int reply = (await _channel.ReceiveAsync(64, ct)).Read<int>(MessageKind.Checkpoint);
            if (reply != version) throw new InvalidDataException("Unexpected adapter version.");
        }
        catch
        {
            // A partial stream cannot be resumed as an ordinary decoder request.
            _worker.Stop();
            throw;
        }
        finally { _channel.Order.Release(); }
    }
}
