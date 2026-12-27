using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Storage;

namespace InfiniteGPU.Compute.Execution;

public sealed partial class DecoderPipeline
{
    private sealed partial class TensorParallelStage
    {
        private int AdapterRanks => Definition.Config.StateSpace != null ? _ranks.Length : _attentionRanks;

        private async ValueTask<DecoderReply> TrainAsync(DecoderRequest request, CancellationToken ct)
        {
            switch (request.Op)
            {
                case DecoderOp.Forward:
                    return await ForwardPartsAsync(request, ct).ConfigureAwait(false);
                case DecoderOp.Loss:
                    return await BackwardPartsAsync(request, ct).ConfigureAwait(false);
                case DecoderOp.Snapshot:
                    return await CallAsync(_ranks[0], request, ct).ConfigureAwait(false);
                case DecoderOp.Restore:
                    // In-process callers supply one canonical adapter. The cluster uses authenticated
                    // private pipes directly on each rank and disallows peer checkpoint commands.
                    var checkpoint = request.Checkpoint ?? throw new InvalidDataException("Missing tensor adapter.");
                    await CallAsync(_ranks[0], request, ct).ConfigureAwait(false);
                    for (int i = 1; i < _ranks.Length; ++i)
                    {
                        byte[] bytes = AdapterArchive.Select(_ranks[i].Definition, [checkpoint]);
                        await CallAsync(_ranks[i], request with { Checkpoint = bytes }, ct).ConfigureAwait(false);
                    }
                    return new(request.Version);
                case DecoderOp.Prepare:
                    if (AdapterRanks > 1) await SynchronizeAdaptersAsync(request, ct).ConfigureAwait(false);
                    break;
                case DecoderOp.Commit:
                case DecoderOp.Abort:
                    break;
                default:
                    throw new InvalidDataException("Unexpected tensor training operation.");
            }
            var replies = await Task.WhenAll(_ranks.Select(r => CallAsync(r, request, ct).AsTask())).ConfigureAwait(false);
            if (replies.Any(r => !double.IsFinite(r.SquaredNorm) || r.SquaredNorm < 0 ||
                    r.Activations != null || r.Checkpoint != null || r.TokenId != -1))
                throw new InvalidDataException("Invalid tensor update acknowledgement.");
            // The complete gradient lives on rank zero. Replicated factors and repeated KV
            // heads must not enter the clipping norm a second time.
            return replies[0];
        }

        private async ValueTask<DecoderReply> ForwardPartsAsync(DecoderRequest request, CancellationToken ct)
        {
            int elements = checked(request.Tokens!.Length * Definition.Config.HiddenSize);
            var first = await CallAsync(_ranks[0], request with { Op = DecoderOp.TensorTrainInput }, ct).ConfigureAwait(false);
            var hidden = Rows(first, elements);
            var pending = new Task<DecoderReply>[_wave];
            var phases = TensorTraining.Phases.For(Definition.Config);
            var phase = new DecoderRequest(phases.First, request.Session, request.Position, request.Version);
            for (int layer = 0; layer < Definition.Layers.Count; ++layer)
            {
                var middle = await ReduceAsync(phase with { Activations = hidden, SequenceLengths = request.SequenceLengths },
                    pending, ct).ConfigureAwait(false);
                hidden = await ReduceAsync(phase with { Op = phases.Second, Activations = middle },
                    pending, ct, phases.FirstResidual ? middle : hidden).ConfigureAwait(false);
            }
            return await CallAsync(_ranks[0], phase with { Op = DecoderOp.TensorTrainOutput, Activations = hidden }, ct)
                .ConfigureAwait(false);
        }

        private async ValueTask<DecoderReply> BackwardPartsAsync(DecoderRequest request, CancellationToken ct)
        {
            var loss = await CallAsync(_ranks[0], request, ct).ConfigureAwait(false);
            int elements = checked(request.Tokens!.Length * Definition.Config.HiddenSize);
            var gradient = Rows(loss, elements);
            var pending = new Task<DecoderReply>[_wave];
            var phases = TensorTraining.Phases.For(Definition.Config);
            var phase = new DecoderRequest(phases.BackwardSecond, request.Session, request.Position, request.Version);
            for (int layer = Definition.Layers.Count - 1; layer >= 0; --layer)
            {
                var middle = await BackwardAsync(phases.BackwardSecond, gradient, gradient).ConfigureAwait(false);
                gradient = await BackwardAsync(phases.BackwardFirst, middle, phases.FirstResidual ? middle : gradient)
                    .ConfigureAwait(false);
            }
            return loss with { Activations = null };

            // y = x + norm(sum_i f_i(x)). The residual derivative reaches x once. All
            // partial functions receive the derivative of the same, fully reduced sum.
            async ValueTask<float[]> BackwardAsync(DecoderOp op, float[] incoming, float[] residual)
            {
                var branch = incoming;
                if (TensorCalls.NormalizedResidual(Definition.Config.Shape))
                {
                    var reply = await CallAsync(_ranks[0], phase with
                        { Op = DecoderOp.TensorBackwardResidual, Activations = incoming }, ct).ConfigureAwait(false);
                    branch = Rows(reply, elements);
                }
                return await ReduceAsync(phase with { Op = op, Activations = branch }, pending, ct, residual).ConfigureAwait(false);
            }
        }

        private async Task SynchronizeAdaptersAsync(DecoderRequest barrier, CancellationToken ct)
        {
            var model = Definition.Config.Shape;
            int rank = Definition.Workload.AdapterRank;
            int tiles = TensorTraining.Tiles(model, rank);
            var pending = new Task<DecoderReply>[_wave];
            for (int index = 0; index < tiles; ++index)
            {
                ct.ThrowIfCancellationRequested();
                var read = barrier with { Op = DecoderOp.TensorReadGradient, Position = index };
                var full = Layout(0, index);
                float[] total = Rows(await CallAsync(_ranks[0], read, ct).ConfigureAwait(false), full.Elements);
                for (int start = 1; start < AdapterRanks; start += pending.Length)
                {
                    int count = Math.Min(pending.Length, AdapterRanks - start);
                    for (int i = 0; i < count; ++i)
                        pending[i] = CallAsync(_ranks[start + i], read, ct).AsTask();
                    await Task.WhenAll(pending.AsSpan(0, count)).ConfigureAwait(false);
                    for (int i = 0; i < count; ++i)
                    {
                        var local = Layout(start + i, index);
                        var reply = await pending[i].ConfigureAwait(false);
                        local.Exchange(full, total, Rows(reply, local.Elements), reduce: true);
                    }
                    Array.Clear(pending, 0, count);
                }
                var write = read with { Op = DecoderOp.TensorWriteGradient };
                await CallAsync(_ranks[0], write with { Activations = total }, ct).ConfigureAwait(false);
                for (int start = 1; start < AdapterRanks; start += pending.Length)
                {
                    int count = Math.Min(pending.Length, AdapterRanks - start);
                    for (int i = 0; i < count; ++i)
                    {
                        var local = Layout(start + i, index);
                        var values = GC.AllocateUninitializedArray<float>(local.Elements);
                        local.Exchange(full, total, values, reduce: false);
                        pending[i] = CallAsync(_ranks[start + i], write with { Activations = values }, ct).AsTask();
                    }
                    await Task.WhenAll(pending.AsSpan(0, count)).ConfigureAwait(false);
                    Array.Clear(pending, 0, count);
                }
            }

            TensorTraining.Tile Layout(int i, int index) =>
                TensorTraining.Tile.At(model, rank, _ranks[i].Definition.Layers.Slice!, index);
        }
    }
}
