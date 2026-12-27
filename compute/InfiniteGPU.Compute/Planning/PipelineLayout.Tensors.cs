using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineLayout
{
    internal TensorBlocks? Sections { get; init; }

    /// <summary>Number of whole heads or feed-forward channels. Zero means that
    /// the inspected block did not expose a compatible pair of projections.</summary>
    public int TensorUnits(int block, bool attention) =>
        (uint)block < (uint)Blocks.Length ? Sections?.Units(block, attention) ?? 0 : 0;

    public int TensorHeadWidth(int block) =>
        TensorUnits(block, true) == 0 ? 0 : Sections!.HeadWidth(block);

    public int TensorStep(int block, bool attention) =>
        TensorUnits(block, attention) == 0 ? 1 : Sections!.Step(block, attention);

    /// <summary>All weights used by this interval, including its share of common
    /// tables. Workspace, runtime and model metadata are charged separately.</summary>
    public BlockFootprint TensorBytes(int block, TensorSection section)
    {
        if (section.Total != TensorUnits(block, section.Attention) || section.First < 0 ||
            section.Count <= 0 || section.First > section.Total - section.Count ||
            section.First % TensorStep(block, section.Attention) != 0 ||
            section.Count % TensorStep(block, section.Attention) != 0)
            throw new InvalidDataException("Invalid encoder tensor interval.");
        var cost = Sections!.Measure(block, section);
        return AllocationMarginPercent == 0 ? cost : cost with
        {
            Resident = checked(cost.Resident + (long)Math.Ceiling(cost.Resident * (decimal)AllocationMarginPercent / 100))
        };
    }
}

/// <summary>Accumulate coefficients during the existing checkpoint header pass.
/// The scheduler can price any interval in constant time without keeping a
/// tensor directory or requesting another copy of the model metadata.</summary>
internal sealed class TensorBlocks
{
    private readonly Block[] _blocks;
    private readonly PipelineNetwork _network;
    private Block _shared, _decoderShared;

    private TensorBlocks(PipelineNetwork network)
    {
        _network = network;
        _blocks = new Block[1 + (network.Denoising?.TextLayers ?? network.PatchImage?.Layers ??
            network.AxialImage?.Levels[^1] ?? network.Layers)];
    }

    internal static TensorBlocks? For(PipelineNetwork network) =>
        network is { Heads: > 0, Expansion: > 0 } && network.Family switch
        {
            PipelineFamily.Diffusion => network.Denoising is { TextSections: true },
            PipelineFamily.Encoder or PipelineFamily.SpeechEncoder => true,
            PipelineFamily.AudioFeatures => network.Waveform is { Conformer: null },
            PipelineFamily.Vision => network.DualAttention == null && network.Depth is not { Backbone: null } &&
                network.PatchVideo is null or { Grid: null, Attention: PatchVideoAttention.Tubelets or
                    PatchVideoAttention.Joint or PatchVideoAttention.Divided },
            PipelineFamily.Sequence => true,
            PipelineFamily.DualEncoder => network.Contrastive != null,
            _ => false
        } ? new(network) : null;

    internal void Include(int block, WeightSlice tensor, BlockFootprint cost)
    {
        bool shared = block == PipelineNetwork.Shared;
        if (!shared && (block <= 0 || block >= _blocks.Length || block == _network.Contrastive?.Bridge)) return;
        // T5 shares its position table within each stack. Use the same stack
        // membership test as the provider when pricing a shared table.
        if (shared) block = _network.SequenceClassifier != null &&
            _network.Includes(tensor.Name, new(_network.EncoderLayers + 1, 1)) ? _network.EncoderLayers + 1 : 1;
        bool paired = _network.PairedAttention(block);
        ref var entry = ref (shared ? ref Shared(paired) : ref _blocks[block]);
        var (width, heads, neurons) = _network.SectionShape(block);
        var axis = EncoderProjection.For(tensor, _network.PackedRows, paired);
        int units = axis.Attention ? heads : neurons;
        int step = axis.Step(tensor, units);
        if (step < 1 || axis.Variable && (cost.Resident % (units / step) != 0 || cost.Transfer % (units / step) != 0))
        {
            entry.Invalid = true;
            return;
        }

        if (tensor.Dimensions.Length == 2 && axis.Mode == EncoderAxis.Final)
        {
            entry.Temporal = tensor.Dimensions[0] == width && tensor.Dimensions[1] == width;
        }
        else if (tensor.Dimensions.Length == 2 && axis.Projection != EncoderMatrix.None)
        {
            if (axis.Cross) entry.CrossProjections |= axis.Projection;
            else entry.Projections |= axis.Projection;
            bool input = axis.Mode != EncoderAxis.Columns;
            int columns = axis.Columns(tensor);
            if ((input ? columns : tensor.Dimensions[0]) != width) entry.Invalid = true;
            int channels = checked((int)(input ? tensor.Dimensions[0] : columns));
            if (axis.Mode == EncoderAxis.Joined) channels /= 3;
            if (axis.Mode == EncoderAxis.GateAndUp) channels /= 2;
            if (axis.Attention)
            {
                // In T5 the projected width can differ from d_model. Derive
                // the width from Q/K/V and check the matching output axis.
                int head = channels / heads;
                if (entry.HeadWidth != 0 && head != entry.HeadWidth) entry.Invalid = true;
                entry.HeadWidth = head;
            }
            else if (channels != neurons) entry.Invalid = true;
        }
        if (axis.Mode == EncoderAxis.Both)
        {
            entry.Attention.Fixed += cost;
            if (paired) entry.Cross.Fixed += cost;
            entry.FeedForward.Fixed += cost;
            return;
        }
        ref var target = ref (axis.Cross ? ref entry.Cross :
            ref (axis.Attention ? ref entry.Attention : ref entry.FeedForward));
        if (axis.Mode == EncoderAxis.Final) target.Final += cost;
        else if (axis.Variable)
        {
            target.Variable += cost;
            target.Step = TensorAlignment.Lcm(Math.Max(1, target.Step), step);
        }
        else target.Fixed += cost;
        if (tensor.Ggml != null || axis is { Format: not null, Auxiliary: false })
            target.RowBytes = Math.Max(target.RowBytes, (long)axis.Columns(tensor) * sizeof(float));
    }

    private ref Block Shared(bool paired) => ref (paired ? ref _decoderShared : ref _shared);

    internal int Units(int block, bool attention)
    {
        bool paired = _network.PairedAttention(block);
        if (block <= 0 || block >= _blocks.Length || Shared(paired).Invalid ||
            _blocks[block] is not { Invalid: false, Projections: EncoderMatrix.Complete } ||
            _network.PatchVideo?.Attention == PatchVideoAttention.Divided && !_blocks[block].Temporal ||
            paired && _blocks[block].CrossProjections != (EncoderMatrix.Packed | EncoderMatrix.Output)) return 0;
        var (_, heads, neurons) = _network.SectionShape(block);
        if (paired && heads > int.MaxValue / 2) return 0;
        return attention ? (paired ? 2 * heads : heads) : neurons;
    }

    internal int HeadWidth(int block) => _blocks[block].HeadWidth;

    internal int Step(int block, bool attention) =>
        TensorAlignment.Lcm(_blocks[block].Step(attention), Shared(_network.PairedAttention(block)).Step(attention));

    internal BlockFootprint Measure(int block, TensorSection section)
    {
        bool paired = _network.PairedAttention(block);
        bool cross = section.Second(paired);
        var local = section.Operator(paired);
        return _blocks[block].Measure(local, cross) + Shared(paired).Measure(local, cross);
    }

    private struct Block
    {
        internal bool Invalid, Temporal;
        internal int HeadWidth;
        internal EncoderMatrix Projections, CrossProjections;
        internal Cost Attention, Cross, FeedForward;
        internal readonly int Step(bool attention) => attention
            ? TensorAlignment.Lcm(Math.Max(1, Attention.Step), Math.Max(1, Cross.Step)) : Math.Max(1, FeedForward.Step);
        internal readonly BlockFootprint Measure(TensorSection section, bool cross) =>
            (cross ? Cross : section.Attention ? Attention : FeedForward).Measure(section);
    }

    private struct Cost
    {
        internal BlockFootprint Fixed, Variable, Final;
        internal int Step;
        internal long RowBytes;
        internal readonly BlockFootprint Measure(TensorSection section)
        {
            long scratch = RowBytes == 0 ? 0 : 3L * Math.Max(RowBytes, PipelinePlanner.ConversionBufferBytes);
            return Fixed + new BlockFootprint(checked(scratch + Share(Variable.Resident)), Share(Variable.Transfer))
                + (section.Ends ? Final : default);

            long Share(long bytes) => checked((long)((Int128)bytes * section.Count / section.Total));
        }
    }
}
