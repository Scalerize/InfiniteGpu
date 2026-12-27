using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

internal sealed partial class ModelWeights
{
    private readonly record struct Delta(LowRankProjection Projection, float Gain);
    private Dictionary<string, List<Delta>>? _deltas;
    private int _deltaTile;

    internal void BindAdapter(PipelineAdapter? adapter, int tile, bool directPixels = false, string? reversed = null)
    {
        if (prefix is not ("transformer." or "transformer_2.") || tile < 1 || _deltas != null)
            throw new InvalidDataException("A video adapter must be bound once to the denoiser.");
        var projections = LowRankProjection.Bind(Slices, adapter, directPixels, prefix[..^1]);
        if (projections.Count == 0) return;
        _deltaTile = tile;
        _deltas = new(StringComparer.Ordinal);
        foreach (var pair in projections.Values)
        {
            string target = pair.Target;
            double alpha = pair.Alpha != null ? this[pair.Alpha].item<float>() : adapter?.Alpha ?? pair.Rank;
            double gain = (adapter?.Scale ?? 1) * (alpha / pair.Rank);
            if (!(alpha is > 0 and <= 3.4e38) || !double.IsFinite(gain) || Math.Abs(gain) > 3.4e38)
                throw new InvalidDataException("Invalid low-rank projection coefficient.");
            // The mapping is expressed relative to the canonical graph. A
            // shift-first destination reverses the order once more.
            if (target == reversed && pair.Output % 2 != 0)
                throw new InvalidDataException("A paired affine projection requires an even output width.");
            var physical = target == reversed ? pair with { Swap = !pair.Swap } : pair;
            if (!_deltas.TryGetValue(target, out var updates)) _deltas.Add(target, updates = []);
            updates.Add(new(physical, (float)gain));
        }
    }

    // Apply (X A^T) B^T one token tile at a time. Never modify a shared
    // checkpoint, allocate B@A, or apply the base bias to the residual.
    private Tensor WithDelta(Tensor input, Tensor output, string name, int first = 0,
        ReadOnlySpan<float> mixture = default)
    {
        if (_deltas != null && _deltas.TryGetValue(name, out var updates))
            foreach (var delta in updates) AddDelta(input, output, delta, first, mixture);
        return output;
    }

    private void AddDelta(Tensor input, Tensor output, Delta delta, int first, ReadOnlySpan<float> mixture)
    {
        var pair = delta.Projection;
        int heads = Math.Max(1, mixture.Length);
        int columns = checked((int)output.size(-1));
        if (input.size(-1) != pair.Input || columns <= 0 || first < 0 ||
            first + (long)columns * heads > pair.TargetRows)
            throw new InvalidDataException("Unexpected low-rank activation width.");
        int end = checked(pair.TargetFirst + pair.Output);
        if (delta.Gain == 0 || first >= end || first + columns * heads <= pair.TargetFirst) return;
        using var scope = NewDisposeScope();
        if (input.ndim > 3 || input.ndim == 3 && input.size(0) > 1)
        {
            // A narrow or broadcast CFG batch need not have contiguous rows.
            // Keep each branch as a view instead of flattening the full input.
            for (long i = 0; i < input.size(0); ++i)
            {
                using var branch = NewDisposeScope();
                AddDelta(input.select(0, i), output.select(0, i), delta, first, mixture);
            }
            return;
        }
        var rows = input.reshape(-1, pair.Input);
        var destination = output.view(-1, columns);
        for (long start = 0; start < rows.size(0); start += _deltaTile)
        {
            cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(_deltaTile, rows.size(0) - start);
            var reduced = Project(rows.narrow(0, start, count), pair.A, null);
            var target = destination.narrow(0, start, count);
            for (int i = 0; i < heads; ++i)
            {
                float gain = mixture.IsEmpty ? delta.Gain : delta.Gain * mixture[i];
                if (!float.IsFinite(gain)) throw new InvalidDataException("Invalid low-rank mixture coefficient.");
                int column = first + i * columns;
                int left = Math.Max(pair.TargetFirst, column), right = Math.Min(end, column + columns);
                if (gain == 0 || left >= right) continue;
                using var window = target.narrow(1, left - column, right - left);
                AddOutputRows(reduced, window, pair, left - pair.TargetFirst, right - left, gain);
            }
        }
    }

    // One output window can cross the boundary between two swapped halves.
    // Read exactly the corresponding rows from B, including the offset of
    // this projection inside a fused Q/K/V or attention/MLP matrix.
    private void AddOutputRows(Tensor reduced, Tensor target, LowRankProjection pair, int first, int count, float gain)
    {
        int width = pair.Swap ? pair.Output / 2 : pair.Output;
        for (int position = 0; position < count;)
        {
            using var part = NewDisposeScope();
            int logical = first + position;
            int local = logical % width;
            int length = Math.Min(count - position, width - local);
            int source = pair.First + (pair.Swap && logical < width ? width : 0) + local;
            var update = ProjectRows(reduced, pair.B, source, length);
            target.narrow(1, position, length).add_(update.mul_(gain));
            position += length;
        }
    }
}
