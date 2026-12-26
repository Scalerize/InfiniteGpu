using System.Numerics;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Execution;

public sealed partial class DecoderPipeline
{
    // Keep a small decode fully parallel. A large prefill is sent in bounded waves instead
    // of making the leader buffer a full-width activation for every participant at once.
    private const long TensorWaveBytes = 64L << 20;

    private static long TensorMessageBytes(TransformerShape model, Workload job) =>
        checked(job.ChunkTokens * DecoderPayload.TensorRowBytes(model, job.LeaderMediaFileBytes > 0, job.ContextTokens));

    private static long TensorPeerBytes(long messageBytes) => checked(4 * messageBytes + (128L << 10));

    /// <summary>Additional memory on the provider coordinating a tensor group. Reserve decoded
    /// inputs, the accumulator, the output and the in-flight transport frames. The bound is
    /// monotone in the chunk length, including at the boundary between two wave sizes.</summary>
    public static long TensorBufferBytes(TransformerShape model, Workload job, int ranks)
    {
        if (ranks <= 1) return 0;
        long message = TensorMessageBytes(model, job), peer = TensorPeerBytes(message);
        return checked((model.Experts == null ? 3 : 4) * message +
            Math.Min((ranks - 1) * peer, Math.Max(TensorWaveBytes, peer)));
    }

    /// <summary>The group occupies one logical stage. Every peer keeps its own KV cache and
    /// computes both projections of its FFN. Only width-sized rows cross a peer link. The
    /// coordinator is the embedding provider, never the broker.</summary>
    private sealed class TensorParallelStage : IDecoderStage
    {
        private readonly IDecoderStage[] _ranks;
        private readonly int _wave;
        private readonly int _attentionRanks;
        private readonly bool _localResidual;
        public StageDefinition Definition => _ranks[0].Definition;

        internal TensorParallelStage(IDecoderStage[] ranks)
        {
            _ranks = ranks;
            var shape = Definition.Config.Shape;
            var job = Definition.Workload;
            TensorSlice.ValidateGroup(shape, job, Array.ConvertAll(ranks, static rank => rank.Definition.Layers));
            foreach (var rank in ranks)
                if (rank.Definition.Workload != job || rank.Definition.Config.Shape != shape ||
                    rank.Definition.Config.ModelType != Definition.Config.ModelType)
                    throw new InvalidDataException("Tensor participants do not share the same model and workload.");
            _wave = (int)Math.Clamp(TensorWaveBytes / TensorPeerBytes(TensorMessageBytes(shape, job)), 1, ranks.Length - 1);
            _attentionRanks = ranks.Count(rank => rank.Definition.Layers.Slice!.Heads > 0);
            _localResidual = TensorCalls.LocalResidual(shape, job);
        }

        public async ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            if (request.Op == DecoderOp.Release)
            {
                await Task.WhenAll(_ranks.Select(rank => CallAsync(rank, request, ct).AsTask())).ConfigureAwait(false);
                return new(request.Version);
            }
            if (request.Op == DecoderOp.Source && Definition.Config.CrossAttention != null)
                return await StoreSourceAsync(request, ct).ConfigureAwait(false);
            if (request.Op != DecoderOp.Decode || request.Tokens is not { Length: > 0 } ids ||
                request.Activations != null || request.RotaryPositions != null || request.LookupRows != null)
                throw new InvalidDataException("A tensor group requires a token sequence.");

            var first = await CallAsync(_ranks[0], request with
                { Op = DecoderOp.TensorInput, SkipProjection = false }, ct).ConfigureAwait(false);
            var width = checked(ids.Length * Definition.Config.HiddenSize);
            var hidden = Rows(first, width, grid: true);
            var pending = new Task<DecoderReply>[_wave];
            var phase = new DecoderRequest(DecoderOp.TensorAttention, request.Session, request.Position, request.Version);
            var config = Definition.Config;
            for (TensorLayer layer = default; layer.Index < Definition.Layers.Count; layer = layer.Next(config.Latent?.Loop))
            {
                int i = layer.Index;
                if (config.StateSpace != null)
                {
                    // The write/read parameters couple all channels. Complete that narrow
                    // projection first, then update each private state and reduce the output.
                    var parameters = await ReduceAsync(phase with
                        { Op = DecoderOp.TensorStateParameters, Activations = hidden }, pending, ct).ConfigureAwait(false);
                    hidden = await ReduceAsync(phase with
                        { Op = DecoderOp.TensorStateStep, Activations = parameters }, pending, ct, hidden).ConfigureAwait(false);
                    continue;
                }
                var index = layer.Cycle == 0 && config.Latent?.Indexed(i) == true ? config.Latent.Index :
                    config.Delta?.Indexed(i) == true ? config.Delta.Index : null;
                hidden = await ReduceAsync(phase with { Activations = hidden, RotaryPositions = first.RotaryPositions,
                    ExtendedContext = request.ExtendedContext }, pending, ct, index: index).ConfigureAwait(false);
                if (Definition.Config.CrossAttention != null)
                    hidden = await ReduceAsync(phase with { Op = DecoderOp.TensorCrossAttention, Activations = hidden },
                        pending, ct).ConfigureAwait(false);
                var ffn = phase with { Op = DecoderOp.TensorFeedForward, Activations = hidden };
                if (Definition.Config.Experts is { } experts && experts.Routed(i))
                {
                    // Resolve ties and near-ties once on the same device. The router runs on
                    // the leader only, before the ordinary FFN broadcast, with no peer round trip.
                    var decision = await CallAsync(_ranks[0], phase with
                        { Op = DecoderOp.TensorRoute, Activations = hidden }, ct).ConfigureAwait(false);
                    DecoderPayload.ValidateRoutes(experts, ids.Length, decision.LookupRows);
                    ffn = ffn with
                    {
                        Activations = Rows(decision, width, lookups: true), LookupRows = decision.LookupRows
                    };
                }
                bool terminalMix = config.Delta?.Streams != null && i + 1 == Definition.Layers.Count;
                hidden = await ReduceAsync(ffn, pending, ct, hidden, terminalMix: terminalMix).ConfigureAwait(false);
            }
            var result = await CallAsync(_ranks[0], phase with { Op = DecoderOp.TensorOutput,
                Activations = hidden, SkipProjection = request.SkipProjection }, ct).ConfigureAwait(false);
            if (request.SkipProjection || Definition.Layers.Slice!.TokenCount == 0) return result;
            return await ProjectAsync(phase with { Op = DecoderOp.TensorProject,
                Position = checked(request.Position + ids.Length), Activations = result.Activations },
                result, pending, ct).ConfigureAwait(false);
        }

        private async ValueTask<DecoderReply> StoreSourceAsync(DecoderRequest request, CancellationToken ct)
        {
            // Only the leader reads the source file. Each attention participant projects
            // the same rows into its local cache, once per window and independent of output length.
            var local = await CallAsync(_ranks[0], request, ct).ConfigureAwait(false);
            int width = Definition.Config.HiddenSize;
            if (local.Activations is not { Length: > 0 } rows || rows.Length % width != 0 ||
                rows.Length / width > Definition.Workload.ChunkTokens)
                throw new InvalidDataException("Incomplete encoder row transfer.");
            var packet = request with { Activations = Rows(local, rows.Length) };
            if (_attentionRanks > 1)
                await Parallel.ForEachAsync(Enumerable.Range(1, _attentionRanks - 1),
                    new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = _wave },
                    async (rank, token) =>
                    {
                        var result = await CallAsync(_ranks[rank], packet, token).ConfigureAwait(false);
                        if (result.Activations != null || result.TokenId != -1 || result.Checkpoint != null ||
                            result.LookupRows != null || result.RotaryPositions != null)
                            throw new InvalidDataException("Unexpected encoder row response.");
                    }).ConfigureAwait(false);
            return local;
        }

        private async ValueTask<DecoderReply> ProjectAsync(DecoderRequest request, DecoderReply leader,
            Task<DecoderReply>[] pending, CancellationToken ct)
        {
            // The vocabulary can dominate a small model's memory. Every participant returns
            // just its best logit. Ascending global IDs reproduce the first-index tie break.
            var best = Eligible(leader, 0) ? leader with { Activations = null } : null;
            for (int first = 1; first < _ranks.Length; first += pending.Length)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(pending.Length, _ranks.Length - first);
                for (int i = 0; i < count; ++i)
                    pending[i] = CallAsync(_ranks[first + i], request, ct).AsTask();
                await Task.WhenAll(pending.AsSpan(0, count)).ConfigureAwait(false);
                for (int i = 0; i < count; ++i)
                {
                    var reply = await pending[i].ConfigureAwait(false);
                    if (Eligible(reply, first + i) && (best == null || reply.Score > best.Score)) best = reply;
                }
                Array.Clear(pending, 0, count);
            }
            return best ?? throw new InvalidDataException("No eligible text prediction.");

            bool Eligible(DecoderReply reply, int index)
            {
                var part = _ranks[index].Definition.Layers.Slice!;
                if (reply.TokenId < part.FirstToken || reply.TokenId >= part.FirstToken + part.TokenCount ||
                    !float.IsFinite(reply.Score) || reply.Checkpoint != null || reply.LookupRows != null ||
                    reply.RotaryPositions != null ||
                    (index == 0 ? reply.Activations?.Length != Definition.Config.HiddenSize : reply.Activations != null))
                    throw new InvalidDataException("Invalid prediction for this vocabulary interval.");
                // A tiny interval can consist entirely of suppressed media transitions.
                // Recheck the global token ID here as workers only see their own logits.
                return Definition.Workload.LeaderMediaFileBytes <= 0 ||
                    Definition.Config.Hybrid is not { Feedback: null } text ||
                    reply.TokenId != text.AudioStartToken && reply.TokenId != text.MixedStartToken;
            }
        }

        private async ValueTask<float[]> ReduceAsync(DecoderRequest phase, Task<DecoderReply>[] pending,
            CancellationToken ct, float[]? residual = null, GroupedKeyIndex? index = null, bool terminalMix = false)
        {
            var input = phase.Activations!;
            float[]? sum = null;
            // A narrow model can assign its entire attention block to one participant.
            // FFN-only ranks never allocate KV or receive a redundant attention message.
            int ranks = phase.Op is DecoderOp.TensorAttention or DecoderOp.TensorCrossAttention ? _attentionRanks : _ranks.Length;
            int elements = phase.Op switch
            {
                DecoderOp.TensorStateParameters => checked(input.Length / Definition.Config.HiddenSize *
                    Definition.Config.StateSpace!.Projected),
                DecoderOp.TensorStateStep => residual!.Length,
                _ => input.Length
            };
            if (index != null && index.SelectionCount(phase.Position, elements / Definition.Config.HiddenSize) > 0)
            {
                // Once the index is active all heads must see the same winning groups.
                // Attach their ids to the existing broadcast, keeping the prefix parallel.
                var leader = await CallAsync(_ranks[0], phase, ct).ConfigureAwait(false);
                index.ValidateSelection(phase.Position, elements / Definition.Config.HiddenSize, leader.LookupRows);
                sum = Rows(leader, elements, lookups: true);
                if (ReferenceEquals(sum, input)) sum = (float[])sum.Clone();
                phase = phase with { LookupRows = leader.LookupRows };
            }
            for (int first = 1; sum == null || first < ranks; first += pending.Length)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(pending.Length, ranks - first);
                // Start network transfers before running the local, potentially synchronous,
                // calculation. Arrival order cannot change the order of floating-point additions.
                for (int i = 0; i < count; ++i)
                    pending[i] = CallAsync(_ranks[first + i], phase, ct).AsTask();
                try
                {
                    if (sum == null)
                    {
                        sum = Rows(await CallAsync(_ranks[0], phase, ct).ConfigureAwait(false), elements);
                        if (ReferenceEquals(sum, input)) sum = (float[])sum.Clone();
                    }
                    for (int i = 0; i < count; ++i)
                    {
                        var reply = await pending[i].ConfigureAwait(false);
                        Add(sum, Rows(reply, elements));
                    }
                }
                catch
                {
                    // A late forward after Release would recreate the sequence and leak its KV cache.
                    await ((Task)Task.WhenAll(pending.AsSpan(0, count))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    throw;
                }
                finally { Array.Clear(pending, 0, count); }
            }
            if (phase.Op == DecoderOp.TensorStateParameters) return sum!;
            if (!_localResidual)
            {
                Add(sum!, residual ?? input);
                return sum!;
            }
            // BF16 rounding and a post-projection norm both belong after the complete sum.
            var result = await CallAsync(_ranks[0], phase with { Op = DecoderOp.TensorResidual,
                Activations = sum, LookupRows = null, RotaryPositions = null, ExtendedContext = false }, ct).ConfigureAwait(false);
            return Rows(result, terminalMix ? Definition.Config.HiddenSize : elements);
        }

        private static async ValueTask<DecoderReply> CallAsync(IDecoderStage rank, DecoderRequest request, CancellationToken ct)
        {
            var response = await rank.RunAsync(request, ct).ConfigureAwait(false);
            if (response.Version != request.Version)
                throw new InvalidDataException("Incompatible tensor participant version.");
            return response;
        }

        private static float[] Rows(DecoderReply reply, int length, bool grid = false, bool lookups = false)
        {
            if (reply.Activations?.Length != length || reply.TokenId != -1 || reply.Checkpoint != null ||
                lookups != (reply.LookupRows != null) || !grid && reply.RotaryPositions != null)
                throw new InvalidDataException("Invalid tensor participant response.");
            return reply.Activations;
        }

        private static void Add(Span<float> sum, ReadOnlySpan<float> part)
        {
            int i = 0;
            if (Vector.IsHardwareAccelerated)
                for (; i <= sum.Length - Vector<float>.Count; i += Vector<float>.Count)
                {
                    var value = new Vector<float>(sum[i..]) + new Vector<float>(part[i..]);
                    if (!Vector.AllWhereAllBitsSet(Vector.IsFinite(value))) throw InvalidSum();
                    value.CopyTo(sum[i..]);
                }
            for (; i < sum.Length; ++i)
                if (!float.IsFinite(sum[i] += part[i])) throw InvalidSum();
            static ArithmeticException InvalidSum() => new("Non-finite tensor contribution.");
        }

        public async ValueTask DisposeAsync()
        {
            await Task.WhenAll(_ranks.Select(static async rank => await rank.DisposeAsync().ConfigureAwait(false)))
                .ConfigureAwait(false);
        }
    }
}
