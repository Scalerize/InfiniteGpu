namespace InfiniteGPU.Compute.Planning;

/// <summary>Within this range the worker opens only the active component and releases it
/// before opening the next one. Without explicit boundaries each layer owns its weights.
/// A stage crossing the range still needs the entire private mapping.</summary>
internal readonly record struct WeightSequence(LayerRange Range, int[]? Boundaries = null)
{
    internal bool Contains(int block) => block >= Range.Start && block < Range.End;

    internal static WeightSequence StartingAt(ReadOnlySpan<WeightSequence> sequences, int start)
    {
        foreach (var sequence in sequences)
            if (sequence.Contains(start)) return sequence;
        return default;
    }

    internal struct Cursor(WeightSequence sequence)
    {
        private BlockFootprint _total;
        private long _active, _peak;
        private bool _mixed;

        internal readonly long Released => _mixed ? 0 : _total.Resident - _peak;

        internal BlockFootprint Include(int block, BlockFootprint next)
        {
            _total += next;
            _mixed |= !sequence.Contains(block);
            if (_mixed) return _total;
            if (sequence.Boundaries == null || Array.BinarySearch(sequence.Boundaries, block) >= 0)
                _active = 0;
            _active = checked(_active + next.Resident);
            _peak = Math.Max(_peak, _active);
            return _total with { Resident = _peak };
        }
    }
}

public sealed partial record PipelineNetwork
{
    internal WeightSequence[] SequentialWeights()
    {
        if (AxialImage != null || Depth?.Backbone != null || ResidualImage != null || Windows?.Image != null ||
            Denoising != null || Mobile != null || PatchVideo is { Independent: false } || PatchImage is { RelativeBias: false } ||
            Contrastive != null)
            return [new(new(0, Blocks))];
        if (Spatial is not { } model) return [];
        // Each encoder and joint layer is read once. The three decoder towers keep
        // their shared projections until their respective final block.
        var cuts = new int[checked(model.DecoderStart + 2)];
        for (int i = 0; i < model.DecoderStart; ++i) cuts[i] = i + 1;
        cuts[^2] = checked(model.DecoderStart + model.Decoder.VoxelBlocks);
        cuts[^1] = checked(model.DecoderStart + model.Decoder.PointStart);
        return [new(new(0, model.Blocks), cuts)];
    }
}
