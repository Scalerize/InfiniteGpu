using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.Runtime.PyTorch;

/// <summary>The parent chooses the executor. The isolated peer can only supply bounded FX requests.</summary>
public static class FxPipeBroker
{
    public static async Task ServeAsync(Stream requests, Stream responses, IFxExecutor executor,
        int maxCalls, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCalls);
        for (int sequence = 1; ; sequence = checked(sequence + 1))
        {
            ct.ThrowIfCancellationRequested();
            var region = await FxPipeProtocol.ReadRegionAsync(requests, sequence, ct).ConfigureAwait(false);
            if (region is null) return;
            if (sequence > maxCalls) throw new InvalidDataException("FX call quota exhausted.");
            var inputs = await FxPipeProtocol.ReadTensorsAsync(requests, region.InputCount, ct).ConfigureAwait(false);
            var result = executor.Execute(region, inputs, ct);
            if (result.Count != region.Outputs.Count) throw new InvalidDataException("Invalid FX response count.");
            await responses.WriteAsync(FxPipeProtocol.Pack([FxPipeProtocol.Reply, sequence, region.Id, result.Count]), ct)
                .ConfigureAwait(false);
            await FxPipeProtocol.WriteTensorsAsync(responses, result, ct, response: region).ConfigureAwait(false);
        }
    }
}
