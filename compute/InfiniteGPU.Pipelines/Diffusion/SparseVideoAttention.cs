using System.Runtime.InteropServices;
using InfiniteGPU.Pipelines.Runtime;
using static InfiniteGPU.Compute.Planning.ParallelVideo;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>VSA2. Route tile pairs globally for each head. Only visual rows
/// receive the learned coarse correction. Text always attends to the entire sequence.
/// Partial tiles contain valid rows only, including when time runs in reverse.</summary>
internal sealed class SparseVideoAttention
{
    private const int Windows = TileLength / 8;
    private readonly int _visual, _text, _count, _keep;
    private readonly long[][] _tiles;
    private readonly Tensor _blocks, _sizes, _windows, _volume, _bias, _valid;

    internal SparseVideoAttention(int frames, int height, int width, int text, bool reverse, double sparsity)
    {
        if (frames < 1 || height < 1 || width < 1 || text < 1 || !(sparsity >= 0 && sparsity <= 1))
            throw new InvalidDataException("Invalid sparse attention grid.");
        static int Groups(int n, int size) => (n - 1) / size + 1;
        checked
        {
            _visual = frames * height * width;
            _text = text;
            int rows = Groups(height, TileRows), columns = Groups(width, TileColumns);
            _count = Groups(frames, TileFrames) * rows * columns;
            _ = _count * _count;
            _keep = _count * Math.Max(1, (int)Math.Ceiling((1 - sparsity) * _count));
            long[] blocks = new long[_visual + text], windows = new long[_visual];
            float[] sizes = new float[_count + Groups(text, TileLength)], volumes = new float[_count * Windows];
            var lists = Enumerable.Range(0, _count).Select(_ => new List<long>()).ToArray();
            for (int t = 0; t < frames; t++)
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int row = ((reverse ? frames - 1 - t : t) * height + y) * width + x;
                int tile = (t / TileFrames * rows + y / TileRows) * columns + x / TileColumns;
                int window = tile * Windows +
                    (t % TileFrames / 2 * (TileRows / 2) + y % TileRows / 2) * (TileColumns / 2) + x % TileColumns / 2;
                lists[tile].Add(row);
                blocks[row] = tile;
                windows[row] = window;
                sizes[tile]++;
                volumes[window]++;
            }
            for (int i = 0; i < text; i++)
            {
                int tile = _count + i / TileLength;
                blocks[_visual + i] = tile;
                sizes[tile]++;
            }
            _tiles = lists.Select(list => list.ToArray()).ToArray();
            _blocks = tensor(blocks);
            _sizes = tensor(sizes).unsqueeze(1);
            _windows = tensor(windows);
            _volume = tensor(volumes).clamp_min_(1).unsqueeze(1);
            _bias = tensor(volumes.Select(n => n == 0 ? float.NegativeInfinity : 0f).ToArray());
            _valid = tensor(volumes.Select(n => n == 0 ? 0f : 1f).ToArray()).unsqueeze(1);
        }
    }

    internal Tensor Apply(Tensor query, Tensor key, Tensor value, Tensor gate, int heads, int tile, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int width = checked((int)query.size(-1) / heads);
        if (width < 1 || tile < 1 || query.shape is not [1, var length, var hidden] || hidden != width * heads ||
            length != _visual + _text || !key.shape.SequenceEqual(query.shape) || !value.shape.SequenceEqual(query.shape) ||
            !gate.shape.SequenceEqual([1L, _visual, hidden]))
            throw new InvalidDataException("The joint attention rows and sparse layout disagree.");
        var result = empty_like(query);
        var gather = empty(length, dtype: ScalarType.Int64);
        int batch = Math.Min(tile, 2 * width);
        for (int head = 0; head < heads; ++head)
        {
            ct.ThrowIfCancellationRequested();
            using var branch = NewDisposeScope();
            Tensor Part(Tensor source) => source.narrow(2, head * width, width).squeeze(0);
            Tensor Pool(Tensor source) => zeros(_sizes.size(0), width, ScalarType.Float32)
                .index_add_(0, _blocks, source, 1).div_(_sizes);
            Tensor Attend(Tensor q, Tensor k, Tensor v) =>
                Neural.AttentionRows(q.unsqueeze(0), k.unsqueeze(0), v.unsqueeze(0), 1, batch, ct).squeeze(0);
            var q = Part(query).contiguous();
            var k = Part(key).contiguous();
            var v = Part(value).contiguous();
            var output = Part(result);
            var coarse = Attend(Pool(q), Pool(k), Pool(v));
            if (_keep == _count * _count) output.copy_(Attend(q, k, v));
            else
            {
                var selection = Route(q, k, width, ct);
                output.narrow(0, _visual, _text).copy_(Attend(q.narrow(0, _visual, _text), k, v));
                for (int i = 0; i < _count; ++i)
                {
                    ct.ThrowIfCancellationRequested();
                    using var part = NewDisposeScope();
                    var selected = Gather(gather, selection, i);
                    var rows = tensor(_tiles[i]);
                    var fine = Attend(q.index_select(0, rows), k.index_select(0, selected), v.index_select(0, selected));
                    output.index_copy_(0, rows, fine);
                }
            }
            output.narrow(0, 0, _visual).add_(Part(gate) * coarse.index_select(0, _blocks.narrow(0, 0, _visual)));
        }
        return result.MoveToOuterDisposeScope();
    }

    private Tensor Gather(Tensor destination, bool[] selected, int query)
    {
        var indices = MemoryMarshal.Cast<byte, long>(destination.bytes);
        for (int i = 0; i < _text; i++) indices[i] = _visual + i;
        int offset = _text;
        for (int i = 0; i < _count; i++)
        {
            if (i != query && !selected[query * _count + i]) continue;
            _tiles[i].CopyTo(indices[offset..]);
            offset += _tiles[i].Length;
        }
        return destination.narrow(0, 0, offset);
    }

    private bool[] Route(Tensor query, Tensor key, int width, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        Tensor Pool(Tensor values) => zeros(_count * Windows, width, ScalarType.Float32)
            .index_add_(0, _windows, values.narrow(0, 0, _visual), 1).div_(_volume);
        var q = Pool(query);
        var k = Pool(key).transpose(0, 1);
        var scores = empty(_count, _count, ScalarType.Float32);
        for (int i = 0; i < _count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var part = NewDisposeScope();
            var scoresForTile = q.narrow(0, i * Windows, Windows).matmul(k).mul_(1 / Math.Sqrt(width)).add_(_bias);
            var probability = scoresForTile.softmax(-1).mul_(_valid.narrow(0, i * Windows, Windows));
            var pooled = probability.view(Windows, _count, Windows).sum([0, 2]).div_(Windows * Windows);
            scores.narrow(0, i, 1).copy_(pooled.unsqueeze(0));
        }
        var indices = scores.flatten().topk(_keep).indexes.contiguous();
        var result = new bool[_count * _count];
        foreach (long index in MemoryMarshal.Cast<byte, long>(indices.bytes)) result[index] = true;
        return result;
    }
}
