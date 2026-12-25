using System.Diagnostics;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static class RelativeScoreChecks
{
    internal static void Verify()
    {
        RelativeEncoderChecks.Verify();
        foreach (var (length, tile, heads, width) in new[]
                 { (1, 1, 1, 1), (2, 1, 3, 5), (11, 7, 4, 3), (16, 16, 4, 8), (31, 1, 2, 16), (53, 12, 3, 16) })
        {
            using var scope = NewDisposeScope();
            var data = new Sample(length, heads, width);
            var mask = TorchSharp.torch.full([length, length], float.NegativeInfinity).triu(1);
            double maximum = 0;
            foreach (bool includeKeys in new[] { false, true })
            {
                var full = data.Reference(0, length, includeKeys);
                foreach (bool masked in new[] { false, true })
                {
                    var q = data.Flatten(data.Query);
                    var k = data.Flatten(data.Key);
                    var expected = Neural.Attention(q, k, q, heads, masked ? full + mask : full);
                    var actual = Neural.AttentionRows(q, k, q, heads, tile, default, (first, rows) =>
                    {
                        var scores = data.Project(first, rows, includeKeys);
                        Compare(full.narrow(2, first, rows), scores);
                        return masked ? scores + mask.narrow(0, first, rows) : scores;
                    });
                    Compare(expected, actual);
                }
            }
            Console.WriteLine($"PASS relative query + key, masks, length={length}, tile={tile}, Δmax={maximum:E2}.");

            void Compare(Tensor expected, Tensor actual)
            {
                double difference = (expected - actual).abs().max().item<float>();
                if (!expected.shape.SequenceEqual(actual.shape) || !(difference < .00001))
                    throw new InvalidDataException($"Invalid relative projection ({difference:E2}).");
                maximum = Math.Max(maximum, difference);
            }
        }
    }

    internal static void Measure(int length, int rows, int heads, int width, int repeats)
    {
        using var scope = NewDisposeScope();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(repeats);
        var sample = new Sample(length, heads, width);
        int start = (length - rows) / 2;
        foreach (bool includeKeys in new[] { false, true })
        {
            var reference = sample.Reference(start, rows, includeKeys);
            var actual = sample.Project(start, rows, includeKeys);
            double difference = (reference - actual).abs().max().item<float>();
            if (!(difference < .00001)) throw new InvalidDataException($"Unexpected relative score ({difference:E2}).");
            var baseline = Median(() => sample.Reference(start, rows, includeKeys));
            var diagonal = Median(() => sample.Project(start, rows, includeKeys));
            Console.WriteLine($"Relative scores {rows}x{length} heads={heads} width={width}, keys={includeKeys} " +
                $"median/{repeats} {baseline:F3} -> {diagonal:F3} ms, speedup {baseline / diagonal:F2}, Δmax={difference:E2}.");
        }

        double Median(Func<Tensor> project)
        {
            var times = new double[repeats];
            for (int i = 0; i < repeats; i++)
            {
                using var pass = NewDisposeScope();
                long start = Stopwatch.GetTimestamp();
                project();
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(times);
            return times[repeats / 2];
        }
    }

    private sealed class Sample
    {
        internal Tensor Query { get; }
        internal Tensor Key { get; }
        private readonly Tensor _table;
        private readonly int _center;

        internal Sample(int length, int heads, int width)
        {
            _center = length + 4;
            var random = new Random(9174);
            var values = new float[length * heads * width * 2];
            var distances = new float[(2 * _center + 1) * width];
            for (int i = 0; i < values.Length; i++) values[i] = random.NextSingle() - .5f;
            for (int i = 0; i < distances.Length; i++) distances[i] = random.NextSingle() - .5f;
            var input = tensor(values).view(1, length, 2, heads, width);
            Query = input.select(2, 0).transpose(1, 2);
            Key = input.select(2, 1).transpose(1, 2);
            _table = tensor(distances).view(-1, width);
        }

        internal Tensor Flatten(Tensor input) => input.transpose(1, 2).reshape(1, input.size(2), -1);

        internal Tensor Project(long start, long rows, bool includeKeys) =>
            RelativeScores.Learned(Query, includeKeys ? Key : null, _table, _center, start, rows, default);

        // Independent, direct definition using the complete distance embedding per pair.
        internal Tensor Reference(long start, long rows, bool includeKeys)
        {
            using var scope = NewDisposeScope();
            long length = Query.size(2), width = Query.size(3);
            var ids = arange(start, start + rows).unsqueeze(1) - arange(length).unsqueeze(0) + _center;
            var table = _table.index_select(0, ids.flatten()).view(rows, length, width);
            var score = einsum("hid,ijd->hij", Query.squeeze(0).narrow(1, start, rows), table);
            if (includeKeys) score.add_(einsum("hjd,ijd->hij", Key.squeeze(0), table));
            return score.unsqueeze(0).div_(Math.Sqrt(width)).MoveToOuterDisposeScope();
        }
    }
}
