using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Hierarchical shifted-window attention, shared by spatial images and time/frequency grids.</summary>
internal sealed partial class WindowEncoder(StageContext stage, WindowGeometry grid, double epsilon, string activation)
{
    private readonly ModelWeights _weights = stage.Weights;

    internal Tensor Transform(Tensor state, ImageFeatureBuffer? maps = null)
    {
        int height = grid.Height, width = grid.Width;
        for (int level = 0; level < grid.Depths.Length; level++)
        {
            string root = grid.Groups + level;
            for (int i = 0; i < grid.Depths[level]; ++i)
            {
                int block = grid.Index(level) + i;
                if (block > grid.Depth) return state;
                if (!stage.Runs(block)) continue;
                if (state.dtype != ScalarType.Float32 ||
                    !state.shape.AsSpan().SequenceEqual([1L, height, width, grid.Channels[level]]))
                    throw new InvalidDataException("Invalid window feature dimensions.");
                stage.Cancellation.ThrowIfCancellationRequested();
                using var section = grid.Image != null && stage.MultiBlockStage
                    ? _weights.Section(key => grid.ImageBlock(key) == block) : null;
                var encoder = section == null ? this : new WindowEncoder(stage with { Weights = section }, grid, epsilon, activation);
                var result = encoder.Block(state, root + ".blocks." + i + ".", level, i % 2 != 0);
                state.Dispose();
                state = result;
                if (maps != null && grid.Image?.Outputs is { } outputs && maps.Count < outputs.Length &&
                    outputs[maps.Count].Block == block)
                {
                    var norm = outputs[maps.Count].Norm;
                    maps.Add(norm == null ? result.alias() : encoder._weights.Norm(result, norm, 1e-5));
                }
                if (i + 1 == grid.Depths[level] && block < grid.Depth)
                {
                    state = encoder.Merge(result, root + ".downsample.");
                    result.Dispose();
                }
            }
            height = (height + 1) / 2;
            width = (width + 1) / 2;
        }
        return state;
    }

    private Tensor Merge(Tensor x, string root)
    {
        using var scope = NewDisposeScope();
        long padH = x.size(1) & 1, padW = x.size(2) & 1;
        if ((padH | padW) != 0) x = nn.functional.pad(x, new long[] { 0, 0, 0, padW, 0, padH });
        long h = x.size(1) / 2, w = x.size(2) / 2;
        // Column-major order within each two by two group matches the trained reduction weights.
        var groups = x.reshape(1, h, 2, w, 2, -1).permute(0, 1, 3, 4, 2, 5).reshape(1, h, w, -1);
        if (grid.Image?.Continuous == true)
            return _weights.Norm(_weights.Linear(groups, root + "reduction"), root + "norm", 1e-5).MoveToOuterDisposeScope();
        var normalized = _weights.Norm(groups, root + "norm", grid.Image == null ? epsilon : 1e-5);
        return _weights.Linear(normalized, root + "reduction").MoveToOuterDisposeScope();
    }

    private Tensor Block(Tensor input, string path, int level, bool shifted)
    {
        using var scope = NewDisposeScope();
        long h = input.size(1), w = input.size(2), features = input.size(-1);
        bool post = grid.Image?.Continuous == true;
        long size = grid.Side(checked((int)h), checked((int)w));
        long offset = shifted && (Math.Min(h, w) > size || grid.Pyramid && !post) ? size / 2 : 0;
        long padH = (size - h % size) % size, padW = (size - w % size) % size;
        var x = post ? input : _weights.Norm(input, path + "layernorm_before", epsilon);
        if ((padH | padW) != 0) x = nn.functional.pad(x, new long[] { 0, 0, 0, padW, 0, padH });
        if (offset > 0) x = x.roll((-offset, -offset), (1, 2));
        long rows = (h + padH) / size, columns = (w + padW) / size;
        Tensor Partition(Tensor data) => data.reshape(rows, size, columns, size, -1).permute(0, 2, 1, 3, 4)
            .reshape(rows * columns, size * size, -1);
        var windows = Partition(x);
        Tensor? positions = null;
        if (offset > 0)
        {
            Tensor Regions(long count)
            {
                var indices = arange(count);
                return indices.ge(count - size).to_type(ScalarType.Float32) + indices.ge(count - offset).to_type(ScalarType.Float32);
            }
            var regions = 3 * Regions(h + padH).view(-1, 1) + Regions(w + padW);
            positions = Partition(regions);
        }
        var context = Attend(windows, positions, path, level, size);
        x = context.reshape(rows, columns, size, size, features).permute(0, 2, 1, 3, 4)
            .reshape(1, h + padH, w + padW, features);
        if (offset > 0) x = x.roll((offset, offset), (1, 2));
        var joined = x.narrow(1, 0, h).narrow(2, 0, w);
        var residual = input + (post ? _weights.Norm(joined, path + "layernorm_before", epsilon) : joined);
        return FeedForward(residual, path, post).MoveToOuterDisposeScope();
    }

    private BiasTable RelativeBias(string path, long side, int level, int heads)
    {
        long length = side * side;
        bool continuous = grid.Image?.Continuous == true;
        var table = continuous ? RelativeTable(path, side, level) : _weights[path + "relative_position_bias_table"];
        if (side == grid.Window && _weights.Optional(path + "relative_position_index") is { } known)
            return new(table, known.reshape(length, length), null, heads, length);
        var axis = arange(side, dtype: ScalarType.Int64);
        var offsets = (axis.view(-1, 1) * (2 * (continuous ? side : grid.Window) - 1) + axis).flatten();
        return new(table, null, offsets, heads, length);
    }

    private readonly record struct BiasTable(Tensor Table, Tensor? Index, Tensor? Offsets, int Heads, long Length)
    {
        internal Tensor Slice(long start, long rows)
        {
            using var scope = NewDisposeScope();
            var index = Index is not null ? Index.narrow(0, start, rows).to_type(ScalarType.Int64) :
                Offsets!.narrow(0, start, rows).view(-1, 1) - Offsets! + Table.size(0) / 2;
            return Table.index_select(0, index.flatten()).view(1, rows, Length, Heads).permute(0, 3, 1, 2).contiguous()
                .MoveToOuterDisposeScope();
        }
    }
}
