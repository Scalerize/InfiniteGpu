using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using CommunityToolkit.HighPerformance;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Retain only the winning groups. Rows before the first full budget need
/// no ranking and an incomplete group is always included outside the budget.</summary>
internal sealed class KeySelection
{
    private readonly int _position;
    private readonly int _rows;
    private readonly int _start;
    private readonly int _group;
    private readonly int _keep;
    private readonly int[] _chosen;

    internal int MaximumKeys => checked(_keep * _group + _group - 1);

    internal int[] Indices => _chosen;

    private KeySelection(int position, int rows, GroupedKeyIndex index, int[]? received = null)
    {
        _position = position;
        _rows = rows;
        _group = index.GroupSize;
        _keep = index.SelectedGroups;
        _start = Math.Max(0, MaximumKeys - position);
        _chosen = received ?? GC.AllocateUninitializedArray<int>(checked((rows - _start) * _keep));
    }

    internal static KeySelection? Receive(int position, int rows, GroupedKeyIndex index, int[]? received)
    {
        int ranked = Math.Min(rows, Math.Max(0, checked(position + rows) - index.Budget));
        if (ranked == 0 && received == null) return null;
        if (received == null || received.Length != (long)ranked * index.Budget)
            throw new InvalidDataException("Missing or unexpected attention selections.");
        var result = new KeySelection(position, rows, index, received);
        for (int row = result._start; row < rows; ++row)
        {
            int previous = -1;
            foreach (int id in result.Winners(row))
            {
                if (id <= previous || id > position + row)
                    throw new InvalidDataException("Attention selections must be ordered, unique and causal.");
                previous = id;
            }
        }
        return result;
    }

    internal static KeySelection Rank(Tensor queries, Tensor keys, int position, GroupedKeyIndex index,
        CancellationToken ct, Tensor? weights = null)
    {
        using var scope = NewDisposeScope();
        int rows = checked((int)queries.size(0));
        var selection = new KeySelection(position, rows, index);
        int heads = index.Heads, width = index.Channels, first = selection._start;
        int groups = checked((int)keys.size(0));
        int pending = rows - first;
        var q = queries.narrow(0, first, pending).reshape(-1, width).to_type(ScalarType.Float32).contiguous();
        var k = keys.to_type(ScalarType.Float32).contiguous();
        // A short single-query scan avoids native dispatch and a score matrix.
        // For larger working sets the backend's tiled GEMM wins even for one row.
        const int scanBytes = 512 * 1024;
        if (pending == 1 && (long)groups * width * sizeof(float) <= scanBytes &&
            q.is_cpu() && k.is_cpu() && (weights is null || weights.is_cpu()) && Vector.IsHardwareAccelerated)
        {
            var a = MemoryMarshal.Cast<byte, float>(q.bytes).AsSpan2D(heads, width);
            var b = MemoryMarshal.Cast<byte, float>(k.bytes).AsSpan2D(groups, width);
            var scales = weights?.select(0, first).to_type(ScalarType.Float32).contiguous();
            selection.RankSingle(a, b, scales is null ? [] : MemoryMarshal.Cast<byte, float>(scales.bytes), ct);
            return selection;
        }
        long bytesPerRow = (long)groups * (heads + 1L) * sizeof(float);
        int tile = (int)Math.Clamp(PipelinePlanner.MaximumPrefixMaskBytes / bytesPerRow, 1, pending);
        var transposed = k.t();
        var ranks = new float[selection._keep];
        for (int start = first; start < rows; start += tile)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int size = Math.Min(tile, rows - start);
            var block = q.narrow(0, (long)(start - first) * heads, (long)size * heads);
            var matches = block.mm(transposed).relu_().view(size, heads, groups);
            if (weights is not null) matches.mul_(weights.narrow(0, start, size).unsqueeze(-1));
            var sums = matches.sum(1).cpu().contiguous();
            var scores = MemoryMarshal.Cast<byte, float>(sums.bytes).AsSpan2D(size, groups);
            for (int row = 0; row < size; ++row)
            {
                ct.ThrowIfCancellationRequested();
                int token = start + row;
                int visible = (position + token + 1) / selection._group;
                var values = scores.GetRowSpan(row);
                var result = selection.Winners(token);
                for (int i = 0; i < visible; ++i) Offer(result, ranks, i, values[i]);
                result.Sort();
            }
        }
        return selection;
    }

    private void RankSingle(ReadOnlySpan2D<float> queries, ReadOnlySpan2D<float> keys,
        ReadOnlySpan<float> scales, CancellationToken ct)
    {
        Span<float> ranks = _keep <= 1024 ? stackalloc float[_keep] : new float[_keep];
        var result = Winners(_start);
        for (int i = 0; i < keys.Height; ++i)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            float score = 0;
            var key = keys.GetRowSpan(i);
            for (int h = 0; h < queries.Height; ++h)
            {
                var query = queries.GetRowSpan(h);
                float dot = MathF.Max(0, Dot(query, key));
                score += scales.IsEmpty ? dot : dot * scales[h];
            }
            // The common positive 1/sqrt(head dimension) cannot change the rank.
            Offer(result, ranks, i, score);
        }
        result.Sort();
    }

    private static float Dot(ReadOnlySpan<float> query, ReadOnlySpan<float> key)
    {
        int j = 0;
        float dot = 0;
        if (Vector512.IsHardwareAccelerated && query.Length >= Vector512<float>.Count)
        {
            var wide = Vector512<float>.Zero;
            for (; j <= query.Length - Vector512<float>.Count; j += Vector512<float>.Count)
                wide = Vector512.MultiplyAddEstimate(Vector512.Create(query[j..]), Vector512.Create(key[j..]), wide);
            dot = Vector512.Sum(wide);
        }
        if (j <= query.Length - Vector<float>.Count)
        {
            var sum = Vector<float>.Zero;
            for (; j <= query.Length - Vector<float>.Count; j += Vector<float>.Count)
                sum = Vector.MultiplyAddEstimate(new Vector<float>(query[j..]), new Vector<float>(key[j..]), sum);
            dot += Vector.Sum(sum);
        }
        for (; j < query.Length; ++j) dot += query[j] * key[j];
        return dot;
    }

    // Fixed-size heap with the least desirable entry at the root. Ties prefer the
    // earlier group so results do not depend on the presence of future masked keys.
    private static void Offer(Span<int> rows, Span<float> ranks, int id, float score)
    {
        if (id < rows.Length)
        {
            int target = id;
            while (target > 0)
            {
                int parent = (target - 1) / 2;
                if (ranks[parent] < score) break;
                rows[target] = rows[parent];
                ranks[target] = ranks[parent];
                target = parent;
            }
            rows[target] = id;
            ranks[target] = score;
            return;
        }
        if (score <= ranks[0]) return;
        int index = 0;
        while (index < rows.Length / 2)
        {
            int child = 2 * index + 1;
            if (child + 1 < rows.Length && (ranks[child + 1] < ranks[child] ||
                ranks[child + 1] == ranks[child] && rows[child + 1] > rows[child])) child++;
            if (score <= ranks[child]) break;
            rows[index] = rows[child];
            ranks[index] = ranks[child];
            index = child;
        }
        rows[index] = id;
        ranks[index] = score;
    }

    private Span<int> Winners(int row) => _chosen.AsSpan((row - _start) * _keep, _keep);

    internal int CopyIndices(int row, Span<long> destination)
    {
        int visible = _position + row + 1;
        int cursor = 0;
        if (row >= _start)
            foreach (int group in Winners(row))
                for (int i = group * _group, end = i + _group; i < end; i++) destination[cursor++] = i;
        for (int i = row < _start ? 0 : visible - visible % _group; i < visible; ++i) destination[cursor++] = i;
        return cursor;
    }

    internal bool Intersects(int offset, int length)
    {
        int end = offset + length;
        for (int row = 0; row < _rows; row++)
        {
            int visible = _position + row + 1;
            if (offset >= visible) continue;
            if (row < _start || visible % _group != 0 && end > visible - visible % _group) return true;
            var winners = Winners(row);
            int i = winners.BinarySearch(offset / _group);
            if (i < 0) i = ~i;
            if (i < winners.Length && winners[i] * _group < end) return true;
        }
        return false;
    }

    internal Tensor Mask(int offset, int length, Device device)
    {
        using var scope = NewDisposeScope();
        var mask = empty(_rows, length, ScalarType.Float32, CPU);
        var cells = MemoryMarshal.Cast<byte, float>(mask.bytes).AsSpan2D(_rows, length);
        for (int row = 0; row < _rows; ++row)
        {
            var line = cells.GetRowSpan(row);
            line.Fill(float.NegativeInfinity);
            int visible = _position + row + 1;
            if (row >= _start)
            {
                var winners = Winners(row);
                int i = winners.BinarySearch(offset / _group);
                if (i < 0) i = ~i;
                for (; i < winners.Length; ++i)
                {
                    int start = winners[i] * _group - offset;
                    if (start >= length) break;
                    line[Math.Max(0, start)..Math.Min(length, start + _group)].Clear();
                }
            }
            int tail = row < _start ? 0 : visible - visible % _group;
            int left = Math.Max(0, tail - offset), right = Math.Min(length, visible - offset);
            if (left < right) line[left..right].Clear();
        }
        return (device.type == TorchSharp.DeviceType.CPU ? mask : mask.to(device)).MoveToOuterDisposeScope();
    }
}
