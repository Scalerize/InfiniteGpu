using System.Numerics;
using System.Runtime.InteropServices;
using static InfiniteGPU.Compute.Models.TriplaneConfiguration;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

internal sealed partial class TriplaneField
{
    private Tensor? _xy;

    // For a regular lattice the first affine map decomposes into three 2D projections.
    // XY is reusable across slices and XZ/YZ across each row. When the planner reduces
    // the tile, compute XY on demand so the memory cost continues to fall.
    internal void Slice(int z, Span<float> density)
    {
        if ((uint)z >= (uint)side || density.Length != checked(side * side)) throw new ArgumentOutOfRangeException();
        if (_xy is null && CacheProjection(side, tile, field)) _xy = CachePlane();
        using var scope = NewDisposeScope();
        var xz = Project(1, z, 1);
        var yz = Project(2, z, 1).transpose(0, 1);
        int height = tile / side;
        for (int first = 0; first < side; first += height)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int rows = Math.Min(height, side - first);
            var xy = _xy?.narrow(0, first, rows) ?? Project(0, first, rows);
            var projected = (xy + xz).add_(yz.narrow(0, first, rows));
            var output = Network(projected.flatten(0, 1), false).contiguous();
            var values = MemoryMarshal.Cast<byte, float>(output.bytes);
            var region = density.Slice(first * side, rows * side);
            for (int i = 0; i < region.Length; ++i) region[i] = Density(values[i]);
        }
    }

    private Tensor CachePlane()
    {
        if (tile == side * side) return Project(0, 0, side);
        var cache = empty(side, side, field.Hidden, ScalarType.Float32);
        int height = tile / side;
        for (int first = 0; first < side; first += height)
        {
            using var batch = NewDisposeScope();
            int rows = Math.Min(height, side - first);
            cache.narrow(0, first, rows).copy_(Project(0, first, rows));
        }
        return cache;
    }

    private Tensor Project(int plane, int start, int count)
    {
        using var scope = NewDisposeScope();
        var grid = empty(1, count, side, 2, ScalarType.Float32);
        var positions = MemoryMarshal.Cast<byte, Vector2>(grid.bytes);
        float step = 2f / (side - 1);
        for (int y = 0; y < count; ++y)
        {
            ct.ThrowIfCancellationRequested();
            float coordinate = (y + start) * step - 1;
            for (int x = 0; x < side; ++x) positions[y * side + x] = new(x * step - 1, coordinate);
        }
        var values = nn.functional.grid_sample(planes.narrow(0, plane, 1), grid, align_corners: false)
            .reshape(planes.size(1), -1).transpose(0, 1);
        Tensor input;
        if (field.Reduction == "concat")
        {
            input = zeros(count * side, field.Features, ScalarType.Float32);
            input.narrow(1, plane * values.size(1), values.size(1)).copy_(values);
        }
        else input = values.div_(3);
        var bias = plane == 0 ? weights.Optional(Decoder + "0.bias") : null;
        return weights.Project(input, Decoder + "0", bias).view(count, side, field.Hidden).MoveToOuterDisposeScope();
    }
}
