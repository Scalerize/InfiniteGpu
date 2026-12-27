using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Planning;

/// <summary>One provider's contiguous attention heads and intermediate channels. The corresponding
/// output projections use the same intervals on their input axis. The first provider owns the
/// embedding, final normalization and all biases after a reduction.</summary>
public sealed record TensorSlice(int Index, int Count, int FirstHead, int Heads,
    int FirstKeyValueHead, int KeyValueHeads, int FirstNeuron, int Neurons)
{
    // Zero retains the existing projection on the input provider. Otherwise only the output
    // rows in this interval are evaluated. Token lookup always stays with the input provider.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int FirstToken { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int TokenCount { get; init; }

    public static bool Supports(TransformerShape model) => MaximumRanks(model) >= 2;

    public static int MaximumRanks(TransformerShape model)
    {
        if (model.Hybrid is { Geometry.Axial: true } || model.Expansion <= 1 ||
            model.StateSpace == null && (model.Heads < 1 || model.KeyValueHeads < 1)
            || RequiresDirectory(model) && model.Storage == null
            || TensorAlignment.For(model) is not { } alignment) return 0;
        return Math.Min(256, model.Expansion / alignment.Neurons);
    }

    internal static bool RequiresDirectory(TransformerShape model) => model.Experts != null ||
        model.Latent != null || model.Delta != null || model.CrossAttention != null;

    internal static bool CanRetain(TransformerShape model) =>
        model.StateSpace == null && model.Hybrid == null && !RequiresDirectory(model);

    internal static bool CanDivideVocabulary(TransformerShape model) =>
        model.CrossAttention == null && model.Hybrid?.Feedback == null;

    internal static int ProjectionCount(TransformerShape model) => model.Absolute != null ||
        model.CrossAttention is not null and not { Relative.Gated: true } ? 2 : 3;

    internal static int AttentionRanks(TransformerShape model, TensorAlignment alignment)
    {
        if (model.StateSpace != null) return 0;
        int group = model.Heads / model.KeyValueHeads;
        return alignment.KeyValueHeads == 1 && group % alignment.Heads == 0
            ? model.Heads / alignment.Heads
            : model.KeyValueHeads / alignment.KeyStep(group);
    }

    public void Validate(TransformerShape model)
    {
        if (Count < 2 || Count > MaximumRanks(model) ||
            (uint)Index >= Count || FirstHead < 0 || Heads < 0 || Heads > model.Heads - FirstHead ||
            Heads == 0 && (Index == 0 && model.StateSpace == null || FirstHead != model.Heads || KeyValueHeads != 0 ||
                FirstKeyValueHead != model.KeyValueHeads) ||
            FirstNeuron < 0 || Neurons < 1 || Neurons > model.Expansion - FirstNeuron ||
            FirstToken < 0 || TokenCount < 0 || TokenCount > model.Vocabulary - FirstToken ||
            TokenCount > 0 && !CanDivideVocabulary(model) ||
            TokenCount == 0 && FirstToken != 0 || TokenCount > 0 && (Count > model.Vocabulary ||
                (Index == 0) != (FirstToken == 0) || (Index == Count - 1) != (FirstToken + TokenCount == model.Vocabulary)))
            throw new InvalidDataException("Invalid decoder tensor interval.");

        // A whole group can be split when there are fewer KV heads than providers. In that case
        // the participants share this one KV head. Never mix two partial groups in a local GQA.
        var alignment = TensorAlignment.For(model)!.Value;
        if (FirstNeuron % alignment.Neurons != 0 || Neurons % alignment.Neurons != 0 ||
            FirstToken % alignment.Tokens != 0 || TokenCount % alignment.Tokens != 0)
            throw new InvalidDataException("A tensor interval cuts a packed group.");
        if (model.StateSpace != null) return;
        int group = model.Heads / model.KeyValueHeads;
        if (FirstHead % alignment.Heads != 0 || Heads % alignment.Heads != 0 ||
            FirstKeyValueHead % alignment.KeyValueHeads != 0 || KeyValueHeads % alignment.KeyValueHeads != 0 ||
            FirstKeyValueHead != FirstHead / group ||
            KeyValueHeads != (FirstHead + Heads - 1) / group - FirstKeyValueHead + 1 ||
            KeyValueHeads > 1 && (FirstHead % group != 0 || Heads % group != 0))
            throw new InvalidDataException("Attention heads do not match the key/value interval.");
        if (model.Experts is { } experts &&
            (!Aligned(experts.Channels) || !Aligned(experts.SharedChannels)))
            throw new InvalidDataException("An expert interval cuts a channel.");
        if (model.Delta is { } delta && ((long)delta.KeyHeads * FirstHead % model.Heads != 0 ||
            (long)delta.KeyHeads * Heads % model.Heads != 0))
            throw new InvalidDataException("A tensor interval cuts a recurrent head group.");
        if (model.Hybrid is { } hybrid && hybrid.Geometry.Operators.Contains('c') &&
            ((long)model.Width * FirstHead % model.Heads != 0 || (long)model.Width * Heads % model.Heads != 0))
            throw new InvalidDataException("A tensor interval cuts a convolution filter.");

        bool Aligned(int width) => (long)width * FirstNeuron % model.Expansion == 0 &&
            (long)width * Neurons % model.Expansion == 0;
    }

    public TransformerShape Local(TransformerShape model)
    {
        Validate(model);
        // The physical directory describes the original checkpoint. The local runtime receives
        // dense tensors whose dimensions are already reduced to this interval.
        bool bias = model.OutputBias && ProjectionPartition.Linear(ProjectionAxis.Contracted).IncludesBias(Index);
        var experts = model.Experts;
        if (experts != null)
            experts = experts with
            {
                Channels = (int)((long)experts.Channels * Neurons / model.Expansion),
                SharedChannels = (int)((long)experts.SharedChannels * Neurons / model.Expansion),
                OutputBias = bias
            };
        var delta = model.Delta;
        if (delta != null)
            delta = delta with
            {
                KeyHeads = (int)((long)delta.KeyHeads * Heads / model.Heads),
                ValueHeads = (int)((long)delta.ValueHeads * Heads / model.Heads)
            };
        var local = model with { Heads = Heads, KeyValueHeads = KeyValueHeads, Expansion = Neurons,
            OutputBias = bias, Storage = null, Experts = experts, Delta = delta };
        if (model.Hybrid is not { } hybrid) return local;
        var geometry = hybrid.Geometry with { Heads = Heads, KeyValueHeads = KeyValueHeads, Expansion = Neurons };
        return local with
        {
            Hybrid = hybrid with { Geometry = geometry },
            ConvolutionWidth = (int)((long)model.Width * Heads / model.Heads)
        };
    }

    public static long RouteBytes(TransformerShape model) => model.Experts is not { } experts ? 0 :
        checked((long)TensorCalls.RouteCount(model) * 2 * experts.Selected * sizeof(int));

    // The full set of experts must be storable, but only top-k projections are evaluated.
    internal static long Channels(TransformerShape shape, bool active)
    {
        checked
        {
            long dense = (long)shape.Expansion * (active ? TensorCalls.ExecutedLayers(shape) : shape.Layers);
            if (shape.Experts is not { } experts) return dense;
            long routed = active ? TensorCalls.RouteCount(shape) : experts.Pattern.AsSpan().Count('e');
            long count = active ? experts.Selected : experts.Count;
            return dense + routed * (count * experts.Channels + experts.SharedChannels - shape.Expansion);
        }
    }

    internal long LayerElements(TransformerShape local, bool active)
    {
        checked
        {
            if (local.CrossAttention is { } cross) return cross.TensorElements(local, Index == 0, false);
            if (local.StateSpace is { } state)
                return (local.BlockElements - (Index != 0 && state.Bias ? local.Width : 0)) * local.Layers;
            if (local.Hybrid is { Geometry: var geometry })
            {
                long width = local.Width, channels = local.ConvolutionWidth;
                long norms = (geometry.SandwichNorm ? 2 : 1) * width;
                long branch = (3 * width * Neurons + norms) * local.Layers;
                if (Heads == 0) return branch;
                long conv = geometry.Operators.AsSpan().Count('c');
                long attention = 2L * width * (local.QueryWidth + (long)local.KeyValueWidth) +
                    2L * local.HeadWidth + (geometry.Gated ? width * Heads : 0);
                long filters = channels * (4 * width + geometry.Kernel) +
                    (geometry.ConvolutionBias ? 4 * channels + (Index == 0 ? width : 0) : 0);
                return branch + norms * local.Layers + attention * (local.Layers - conv) + filters * conv;
            }
            int visits = active ? TensorCalls.ExecutedLayers(local) : local.Layers;
            long elements = local.BlockElements * visits;
            if (Index == 0 && local.Latent?.Loop is { } loop) elements += (local.Width + 1L) * loop.Cycles;
            if (local.Delta?.Streams is { } streams)
            {
                elements -= (Heads == 0 ? 1L : 2L) * local.Width * visits;
                if (Index == 0) elements += streams.TensorElements(local, false);
            }
            if (Index == 0 && TensorSelection.For(local) is { } selection)
                elements += selection.Elements(local, false);
            if (Index > 0 && local.FeedForwardBias && local.Absolute == null)
                elements -= (long)local.Width * visits;
            if (Heads == 0)
            {
                long norms = local.Absolute != null || local.Residuals != null || local.Gated != null ? 2 : 1;
                elements -= (norms * local.Width + (local.QueryKeyNorm ? 2L * local.HeadWidth : 0)) * visits;
            }
            else if (local.Delta is { } delta)
            {
                long dense = 2L * local.Width * (local.QueryWidth + (long)local.KeyValueWidth) + 2L * local.HeadWidth;
                elements += delta.TensorElements(local, false) - dense * local.Layers;
            }
            else if (local.Latent is { } latent)
            {
                long dense = 2L * local.Width * (local.QueryWidth + (long)local.KeyValueWidth) +
                    (local.AttentionBias ? local.QueryWidth + 2L * local.KeyValueWidth : 0) +
                    (local.OutputBias ? local.Width : 0);
                elements += (latent.TensorElements(local, false) - dense) * visits;
            }
            if (local.Experts is not { } experts) return elements;
            long routed = active ? TensorCalls.RouteCount(local) : experts.Pattern.AsSpan().Count('e');
            long gates = Index == 0 ? (long)experts.Count * (local.Width + (experts.CorrectionBias ? 1L : 0)) : 0;
            if (experts.SharedChannels > 0 && !experts.SharedAdditive) gates += local.Width;
            return elements + gates * routed +
                3L * local.Width * (Channels(local, active) - (long)local.Expansion * visits);
        }
    }

    // Attribute one copy of the logical work. Shared KV heads and per-rank normalization
    // must not multiply a task's charge. A distributed vocabulary still projects each row once.
    public decimal Fraction(TransformerShape model)
    {
        decimal attention = 2m * (model.QueryWidth + (decimal)model.KeyValueWidth) +
            (model.Gated == null ? 0 : model.QueryWidth);
        if (model.Latent is { } latent) attention = latent.TensorElements(model, false) / (decimal)model.Width;
        if (model.Delta is { } delta)
            attention = delta.TensorElements(model, false) / ((decimal)model.Width * model.Layers);
        if (model.CrossAttention != null) attention = 8m * model.QueryWidth;
        if (model.Hybrid is { Geometry: var geometry })
        {
            long conv = geometry.Operators.AsSpan().Count('c');
            attention = ((model.Layers - conv) * (attention + (geometry.Gated ? model.Heads : 0)) +
                conv * (4m * model.Width + geometry.Kernel)) / model.Layers;
        }
        decimal projections = ProjectionCount(model);
        decimal ffn = projections * Channels(model, true);
        int visits = TensorCalls.ExecutedLayers(model);
        decimal body = visits * attention + ffn;
        decimal share = visits * attention * Heads / Math.Max(1, model.Heads) + ffn * Neurons / model.Expansion;
        decimal output = model.Hybrid is { Feedback: not null } text
            ? text.Layout.FeedbackElements / (decimal)model.Width : model.Vocabulary;
        decimal ranking = TensorSelection.For(model)?.Elements(model, false) / (decimal)model.Width ?? 0;
        ranking += model.Delta?.Streams?.TensorElements(model, false) / (decimal)model.Width ?? 0;
        if (model.Latent?.Loop is { } loop) ranking += (model.Width + 1m) * loop.Cycles / model.Width;
        return (share + (Index == 0 ? ranking : 0) + (TokenCount > 0 ? TokenCount : Index == 0 ? output : 0))
            / (body + ranking + output);
    }

    public static void ValidateGroup(TransformerShape model, Workload job, ReadOnlySpan<LayerRange> ranges)
    {
        if (ranges.IsEmpty || ranges[0].Slice == null)
        {
            foreach (var range in ranges)
                if (range.Slice != null || range.Section != null || range.SliceRetention != null)
                    throw new InvalidDataException("Unexpected partial tensor group.");
            return;
        }
        int nextHead = 0, nextNeuron = 0, nextToken = 0;
        bool vocabulary = ranges[0].Slice!.TokenCount > 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            var range = ranges[i];
            if (range.Slice is not { } slice || slice.Index != i || slice.Count != ranges.Length ||
                slice.FirstHead != nextHead || slice.FirstNeuron != nextNeuron ||
                slice.FirstToken != nextToken || (slice.TokenCount > 0) != vocabulary)
                throw new InvalidDataException("Incomplete or overlapping tensor group.");
            slice.ValidateAssignment(model, job, range);
            nextHead += slice.Heads;
            nextNeuron += slice.Neurons;
            nextToken += slice.TokenCount;
        }
        if (nextHead != model.Heads || nextNeuron != model.Expansion || vocabulary && nextToken != model.Vocabulary)
            throw new InvalidDataException("Incomplete tensor dimensions.");
    }

    internal void ValidateAssignment(TransformerShape model, Workload job, LayerRange layers)
    {
        Validate(model);
        if (layers.Start != 0 || layers.Count != model.Layers || layers.Section != null ||
            !TensorTraining.Supports(model, job) || job.Training && (TokenCount != 0 || layers.SliceRetention != null) ||
            job.AdapterRank is < 0 or > 512 ||
            job.PhaseWeights || job.ResidentProjections != null || job.MatrixWorkspaceBytes != 0 ||
            Index > 0 && TokenCount == 0 && layers.SliceRetention?.Head == true ||
            !CanRetain(model) && layers.SliceRetention != null)
            throw new InvalidDataException("Unsupported tensor assignment.");
        layers.SliceRetention?.Validate(model, job.StreamWeights);
    }
}
