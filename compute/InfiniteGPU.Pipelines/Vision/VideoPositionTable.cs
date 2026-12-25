using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Time, row and column occupy equal even portions of each head. Within
/// each portion the two copies of the frequency band rotate adjacent pairs.
/// A head can have a trailing unrotated portion.</summary>
internal sealed class VideoPositionTable
{
    private readonly Tensor _sin, _cos;
    private readonly int _tokens, _heads, _width, _rotated;

    internal VideoPositionTable(PatchVideoGeometry clip)
    {
        using var scope = NewDisposeScope();
        _tokens = clip.Tokens;
        _heads = clip.Heads;
        _width = clip.Width / clip.Heads;
        int bands = _width / 6;
        _rotated = 6 * bands;
        var grid = new RotaryGrid(0, clip.ImageSize / clip.PatchHeight, clip.ImageSize / clip.PatchWidth,
            clip.NumFrames / clip.Depth);
        var coordinates = new RotaryGridMap([grid]).Read(0, _tokens);
        var table = empty(_tokens, 1, _rotated, ScalarType.Float32, CPU);
        var values = MemoryMarshal.Cast<byte, float>(table.bytes);
        var frequencies = new float[bands];
        for (int j = 0; j < bands; ++j) frequencies[j] = 1 / MathF.Pow(10000f, (float)j / bands);
        int start = 0;
        foreach (int position in coordinates)
        {
            for (int j = 0; j < bands; ++j)
                values[start + j] = values[start + j + bands] = position * frequencies[j];
            start += 2 * bands;
        }
        _cos = table.cos().MoveToOuterDisposeScope();
        _sin = table.sin().MoveToOuterDisposeScope();
    }

    internal void Apply(Tensor state, int rows, CancellationToken ct, int? groupHeads = null)
    {
        int heads = groupHeads ?? _heads;
        if (rows < 1 || heads < 1 || heads > _heads || state.dtype != ScalarType.Float32 ||
            !state.shape.AsSpan().SequenceEqual([1L, _tokens, (long)heads * _width]))
            throw new InvalidDataException("Invalid temporal rotary input.");
        if (_rotated == 0) return;
        using var scope = NewDisposeScope();
        var values = state.view(_tokens, heads, _width).narrow(2, 0, _rotated);
        for (int start = 0; start < _tokens;)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int count = Math.Min(rows, _tokens - start);
            Tensor Pairs(Tensor x) => x.narrow(0, start, count).view(count, x.size(1), _rotated / 2, 2);
            var pair = Pairs(values);
            var c = Pairs(_cos);
            var s = Pairs(_sin);
            var left = pair.select(3, 0);
            var right = pair.select(3, 1);
            var add = left * s.select(3, 1);
            left.mul_(c.select(3, 0)).sub_(right * s.select(3, 0));
            right.mul_(c.select(3, 1)).add_(add);
            start += count;
        }
    }
}
