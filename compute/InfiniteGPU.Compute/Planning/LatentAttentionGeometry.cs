using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Low-rank projections with a shared positional key. The rotary part
/// follows the content channels in attention and precedes them in the index.</summary>
public sealed record LatentAttentionGeometry(int QueryRank, int KeyValueRank, int Content, int Rotary,
    int Value, bool Interleave, GroupedKeyIndex? Index, string Pattern, bool IndexInterleave, DecoderLoop? Loop)
{
    internal const string Implementation = "latent_attention";
    public bool Indexed(int layer) => Pattern[layer] == 'i';
    public bool Shared(int layer) => Pattern[layer] == 's';
    public int PredictionLayers { get; init; }

    // The compressed Q/KV projections are common inputs to the assigned heads. Each
    // attention participant keeps those rows, even when it owns only one output head.
    internal long TensorElements(TransformerShape local, bool stream)
    {
        checked
        {
            if (local.Heads == 0) return 0;
            long q = local.QueryWidth, joint = (long)KeyValueRank + Rotary;
            long vectors = QueryRank + (long)KeyValueRank +
                (local.AttentionBias ? (QueryRank == 0 ? q : QueryRank) + joint : 0) +
                (local.OutputBias ? local.Width : 0);
            if (stream) return vectors;
            long query = QueryRank == 0 ? q * local.Width : (q + local.Width) * QueryRank;
            long keyValue = joint * local.Width + (long)local.Heads * (Content + Value) * KeyValueRank;
            return vectors + query + keyValue + (long)local.Width * local.Heads * Value;
        }
    }

    internal void Validate(TransformerShape model)
    {
        if (QueryRank < 0 || KeyValueRank < 1 || Content < 1 || Rotary < 2 || Rotary % 2 != 0 ||
            Value < 1 || Value > model.HeadWidth || (long)Content + Rotary != model.HeadWidth ||
            model.KeyValueHeads != model.Heads || model.QueryKeyNorm || model.SlidingWindow != 0 ||
            model.Absolute != null || model.Delta != null || model.Gated != null || model.CrossAttention != null ||
            model.Hybrid != null || model.StateSpace != null || model.Residuals != null || model.PartialRotation != null ||
            model.Storage?.IsGguf == true || PredictionLayers < 0 || Pattern == null || Pattern.Length != model.Layers ||
            Pattern.Length == 0 || Pattern[0] == 's' || Pattern.AsSpan().ContainsAnyExcept("fis") ||
            (Index != null) != Pattern.Contains('i') || Pattern.Contains("fs", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid latent attention geometry.");
        _ = checked(KeyValueRank + Rotary);
        _ = checked(model.Heads * (Content + Value));
        if (Index != null)
        {
            if (Index.Heads < 1 || Index.Channels < Rotary || !int.IsPow2(Index.Channels) ||
                Index.GroupSize != 1 || Index.Budget < 1 || QueryRank == 0)
                throw new InvalidDataException("Invalid sparse attention index.");
            _ = checked(Index.Heads * Index.Channels);
        }
        Loop?.Validate(model.Layers);
    }

    internal long Workspace(TransformerShape model, Workload job, LayerRange layers)
    {
        checked
        {
            long rows = job.ChunkTokens;
            long active = rows * (3L * QueryRank + 3L * KeyValueRank + 3L * model.QueryWidth) * sizeof(float);
            int indexed = Pattern.AsSpan(layers.Start, layers.Count).Count('i');
            int loop = Loop?.Overlap(layers) ?? 0;
            if (loop > 0 && layers.Slice is not { Index: > 0 })
                active += rows * (model.Width + 1L) * sizeof(float) * job.EvaluationSlots;
            if (Index is { } index && index.RequiresSelection(job.ContextTokens))
            {
                if (layers.Slice is { Index: > 0 })
                    return active + index.Workspace(model, job, true) +
                        rows * index.Budget * sizeof(int) * loop * job.EvaluationSlots;
                active += indexed * index.HistoryBytes(model, job) * job.EvaluationSlots + index.Workspace(model, job);
                active += (long)index.Heads * model.Width * sizeof(float);
                // Keep the first pass selections until the last pass over this chunk.
                active += rows * index.Budget * sizeof(int) * (loop + 1L) * job.EvaluationSlots;
            }
            return active;
        }
    }
}

/// <summary>One interval of physical layers is evaluated repeatedly. Only the
/// first pass uses the global bank. Further passes each own a local window.</summary>
public sealed record DecoderLoop(int Start, int Length, int Cycles, int Window, string GatePrefix)
{
    [JsonIgnore] public int End => checked(Start + Length);
    public int Overlap(LayerRange layers) => Math.Max(0, Math.Min(layers.End, End) - Math.Max(layers.Start, Start));
    public string Gate(int cycle) => FormattableString.Invariant($"{GatePrefix}{cycle}.");
    public bool ContainsStart(LayerRange layers) => layers.Start <= Start && Start < layers.End;
    public bool ContainsEnd(LayerRange layers) => layers.Start < End && End <= layers.End;

    // At a split loop, the entry stage blends each returned pass with its
    // original input. The exit stage resumes the suffix after the final blend.
    public int Visits(LayerRange layers) => Overlap(layers) == 0 || ContainsStart(layers) && ContainsEnd(layers)
        ? 1 : checked(Cycles + (ContainsStart(layers) || ContainsEnd(layers) ? 1 : 0));

    internal void Validate(int layers)
    {
        if (Length < 1 || Start < 0 || Start > layers - Length || Cycles < 1 || Window < 1 ||
            string.IsNullOrEmpty(GatePrefix) || GatePrefix.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.')))
            throw new InvalidDataException("Invalid decoder loop.");
        _ = checked(layers + Length * (Cycles - 1));
    }
}
