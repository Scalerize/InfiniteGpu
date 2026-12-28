using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.Runtime.PyTorch;

/// <summary>Single in-flight call. The host owns the streams and must close them when either peer fails.</summary>
public sealed class FxPipeExecutor(Stream requests, Stream responses) : IFxExecutor
{
    private int _sequence;
    private int _busy;
    private bool _faulted;

    public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException("Concurrent FX calls.");
        try
        {
            if (_faulted) throw new InvalidOperationException("The FX channel is closed.");
            return InvokeAsync(region, inputs, ct).GetAwaiter().GetResult();
        }
        catch
        {
            _faulted = true;
            throw;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private async Task<FxTensor[]> InvokeAsync(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
    {
        if (inputs.Count != region.InputCount) throw new InvalidDataException("Invalid FX input count.");
        int sequence = checked(++_sequence);
        await requests.WriteAsync(FxPipeProtocol.Encode(region, sequence), ct).ConfigureAwait(false);
        await FxPipeProtocol.WriteTensorsAsync(requests, inputs, ct).ConfigureAwait(false);
        var head = await FxPipeProtocol.ReadWordsAsync(responses, 4, ct).ConfigureAwait(false);
        if (head[0] != FxPipeProtocol.Reply || head[1] != sequence || head[2] != region.Id || head[3] != region.Outputs.Count)
            throw new InvalidDataException("Unexpected FX reply.");
        return await FxPipeProtocol.ReadTensorsAsync(responses, head[3], ct, response: region).ConfigureAwait(false);
    }
}
