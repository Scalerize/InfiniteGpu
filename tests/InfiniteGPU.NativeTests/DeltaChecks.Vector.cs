using System.Diagnostics;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

internal static partial class DeltaChecks
{
    internal static void VectorBenchmark(int threads)
    {
        set_num_threads(threads);
        using var frozen = no_grad();
        long baseline = Tensor.TotalCount;
        foreach (var (count, heads, width) in new[]
            { (1, 8, 16), (1, 8, 32), (256, 8, 32), (19, 4, 64), (32, 8, 64), (8, 17, 64),
              (1, 32, 128), (32, 32, 128), (5, 2, 256) })
        {
            using var scope = NewDisposeScope();
            using var rng = new Generator(972, CPU);
            Tensor Sample(params long[] shape) => rand(shape, generator: rng);
            var q = (Sample(count, heads, width) - .5) / Math.Sqrt(width);
            var k = (Sample(count, heads, width) - .5) / Math.Sqrt(width / 12d);
            var v = Sample(count, 2 * heads, width).narrow(1, heads, heads);
            var rates = Sample(count, heads).mul_(.5).add_(.5);
            var beta = Sample(count, heads);
            var before = Sample(heads, width, width);
            if (!DeltaVector.Supports(q, before)) continue;
            var scalar = before.clone();
            var vector = before.clone();
            var expected = DeltaAttention.Update(q, k, v, rates, beta, scalar, default);
            var actual = DeltaVector.Update(q, k, v, rates, beta, vector, threads, default);
            var serial = before.clone();
            var prior = DeltaVector.Update(q, k, v, rates, beta, serial, 1, default);
            if (!prior.bytes.SequenceEqual(actual.bytes) || !serial.bytes.SequenceEqual(vector.bytes))
                throw new InvalidDataException("Parallel heads changed a state or output.");
            double diff = Math.Max((actual - expected).abs().max().item<float>(), (scalar - vector).abs().max().item<float>());
            if (!(diff < 2e-5)) throw new InvalidDataException($"Incorrect recurrent update {diff:E3}.");
            var native = new double[11];
            var managed = new double[11];
            var single = new double[11];
            for (int i = -3; i < native.Length; ++i)
            {
                bool reversed = (i & 1) != 0;
                double left = Elapsed(reversed ? threads : 1);
                double right = threads == 1 ? left : Elapsed(reversed ? 1 : threads);
                double reference = Elapsed(0);
                if (i >= 0)
                {
                    native[i] = reference;
                    (single[i], managed[i]) = reversed ? (right, left) : (left, right);
                }
            }
            double a = native.Order().ElementAt(5), b = managed.Order().ElementAt(5);
            double c = single.Order().ElementAt(5);
            Console.WriteLine($"PASS {count}x{heads}x{width} Δ={diff:E2} native={a:F3}ms vector={b:F3}ms " +
                $"ratio={a / b:F2}x vs single={c:F3}ms speedup={c / b:F2}x.");

            double Elapsed(int workers)
            {
                using var run = NewDisposeScope();
                var state = before.clone();
                long tick = Stopwatch.GetTimestamp();
                _ = workers != 0 ? DeltaVector.Update(q, k, v, rates, beta, state, workers, default)
                    : DeltaAttention.Update(q, k, v, rates, beta, state, default);
                return Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            }
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
    }
}
