using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.KernelTests;

/// <summary>Compare the bounded ranker, sparse gather and paged masks to a full FP64 sort.</summary>
internal static class IndexedAttentionChecks
{
    internal static void Run(CancellationToken ct)
    {
        using var frozen = inference_mode();
        var random = new Random(1577);
        int cases = 0, rows = 0;
        void Check(GroupedKeyIndex index, int total, int count, bool tied = false)
        {
            ct.ThrowIfCancellationRequested();
            var type = (cases % 3) switch
            {
                0 => ScalarType.Float32,
                1 => ScalarType.BFloat16,
                _ => ScalarType.Float16
            };
            Compare(index, total, count, random, type, tied, ct);
            rows += count;
            cases++;
        }

        foreach (int width in new[] { 1, 3, 7, 8, 15, 16, 17, 31, 32, 63, 64, 127, 128, 129, 257 })
        {
            int group = random.Next(1, 9);
            int keep = random.Next(1, 12);
            var index = new GroupedKeyIndex(random.Next(1, 7), width, group, keep * group + random.Next(group));
            int first = (keep + 1) * group;
            int total = first + random.Next(1, 13) * group + random.Next(group);
            Check(index, first, first); // Only the final query needs ranking.
            Check(index, total, 1);
            Check(index, total, total);
            Check(index, total, random.Next(2, total));
            Check(index, total, 1, tied: true);
            Check(index, total, total, tied: true);
        }
        Check(new(1, 9, 1, 1), 13, 4);
        Check(new(2, 11, 3, 3 * 1025), 3197, 1); // Larger than the stack scratch space.
        // Force two matrix products and a short final tile.
        const int groups = 2048, heads = 7;
        int tile = PipelinePlanner.MaximumPrefixMaskBytes / (groups * (heads + 1) * sizeof(float));
        Check(new(heads, 3, 2, 19), groups * 2 + 1, tile + 3);
        Cancel(1);
        Cancel(7);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            cases, rows, cancellations = 2, simd = Vector.IsHardwareAccelerated, lanes = Vector<float>.Count
        }));

        var shape = new GroupedKeyIndex(4, 128, 4, 2048);
        foreach (int tokens in new[] { 4096, 8192, 65536 })
        {
            Benchmark(shape, tokens, 1, ct);
            Benchmark(shape, tokens, 64, ct);
        }
    }

    private static void Compare(GroupedKeyIndex index, int total, int rows, Random random, ScalarType type,
        bool tied, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        // Small dyadic values make every product and sum exact, including ties on SIMD and BLAS.
        float[] Samples(int length) => Enumerable.Range(0, length).Select(_ => random.Next(-8, 9) / 8f).ToArray();
        int groups = total / index.GroupSize;
        var queries = Samples(rows * index.Heads * index.Channels);
        var keys = Samples(groups * index.Channels);
        if (tied) Array.Clear(keys);
        var q = tensor(queries).view(rows, index.Heads, index.Channels).to_type(type);
        var k = tensor(keys).view(groups, index.Channels).to_type(type);
        if (type != ScalarType.Float32)
        {
            q = q.transpose(1, 2).contiguous().transpose(1, 2);
            k = k.t().contiguous().t();
        }
        int position = total - rows;
        var selected = KeySelection.Rank(q, k, position, index, ct);
        int capacity = index.Budget - index.Budget % index.GroupSize + index.GroupSize - 1;
        if (selected.MaximumKeys != capacity) throw new ArithmeticException("Incorrect gather capacity.");
        var destination = new long[capacity];
        var expected = new long[rows][];
        for (int row = 0; row < rows; row++)
        {
            expected[row] = Reference(index, queries, keys, row, position + row + 1);
            int count = selected.CopyIndices(row, destination);
            if (!destination.AsSpan(0, count).SequenceEqual(expected[row]))
                throw new ArithmeticException($"Incorrect keys for {index}, row {row} at position {position}.");
        }
        Page(selected, expected, 0, total);
        Page(selected, expected, total, index.GroupSize);
        // Slice through group boundaries, including pages that contain no winning group.
        for (int offset = 0; offset < total; offset += random.Next(1, Math.Max(3, total / 5)))
            Page(selected, expected, offset, random.Next(1, index.GroupSize * 2 + 2));
    }

    private static long[] Reference(GroupedKeyIndex index, float[] queries, float[] keys, int row, int visible)
    {
        int width = index.Channels, size = index.GroupSize;
        double Score(int group)
        {
            double score = 0;
            for (int head = 0; head < index.Heads; ++head)
            {
                double dot = 0;
                int start = (row * index.Heads + head) * width;
                for (int i = 0; i < width; ++i) dot += (double)queries[start + i] * keys[group * width + i];
                score += Math.Max(0, dot);
            }
            return score / Math.Sqrt(width);
        }
        int complete = visible / size;
        return Enumerable.Range(0, complete).OrderByDescending(Score).ThenBy(i => i)
            .Take(index.Budget / size).Order().SelectMany(group => Enumerable.Range(group * size, size))
            .Concat(Enumerable.Range(complete * size, visible % size)).Select(i => (long)i).ToArray();
    }

    private static void Page(KeySelection selected, long[][] expected, int offset, int length)
    {
        using var mask = selected.Mask(offset, length, CPU);
        var values = MemoryMarshal.Cast<byte, float>(mask.bytes);
        if (mask.size(0) != expected.Length || mask.size(1) != length) throw new ArithmeticException("Mask dimensions.");
        bool live = false;
        for (int row = 0; row < expected.Length; row++)
        {
            var ids = expected[row];
            int cursor = 0;
            while (cursor < ids.Length && ids[cursor] < offset) cursor++;
            for (int i = 0; i < length; ++i)
            {
                bool hit = cursor < ids.Length && ids[cursor] == offset + i;
                if (hit) cursor++;
                live |= hit;
                if (values[row * length + i] != (hit ? 0f : float.NegativeInfinity))
                    throw new ArithmeticException($"Incorrect mask at row {row}, column {offset + i}.");
            }
        }
        if (selected.Intersects(offset, length) != live)
            throw new ArithmeticException($"Incorrect page intersection at {offset} for {length} keys.");
    }

    private static void Cancel(int count)
    {
        using var scope = NewDisposeScope();
        var index = new GroupedKeyIndex(2, 9, 4, 8);
        var cancelled = new CancellationToken(canceled: true);
        try
        {
            KeySelection.Rank(zeros(count, 2, 9), zeros(1024, 9), 4096 - count, index, cancelled);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancelled) { return; }
        throw new InvalidOperationException("Cancelled selection did not stop.");
    }

    private static void Benchmark(GroupedKeyIndex index, int tokens, int rows, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var q = randn(rows, index.Heads, index.Channels);
        var k = randn(tokens / index.GroupSize, index.Channels);
        int iterations = Math.Max(1, 262144 / tokens / rows);
        var samples = new double[7];
        for (int pass = -2; pass < samples.Length; ++pass)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; ++i) KeySelection.Rank(q, k, tokens - rows, index, ct);
            if (pass >= 0) samples[pass] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / iterations;
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            index, tokens, rows, iterations, keyBytes = k.numel() * sizeof(float), simd = Vector.IsHardwareAccelerated,
            medianMicroseconds = samples.Order().ElementAt(samples.Length / 2), samples
        }));
    }
}
