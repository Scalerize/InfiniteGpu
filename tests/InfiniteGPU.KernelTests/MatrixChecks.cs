using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.KernelTests;

internal static class MatrixChecks
{
    internal static void Run(int threads, CancellationToken ct)
    {
        ValidateChoice();
        using var frozen = inference_mode();
        ValidateFallback();
        foreach (var (m, k, n) in new (int, int, int)[]
        {
            (2, 4, 6), (64, 256, 96), (128, 576, 1536), (256, 512, 2048), (512, 1024, 1024),
            (1024, 2048, 1024), (1024, 2048, 5504), (1024, 5504, 2048), (2048, 2048, 2048)
        })
        {
            ct.ThrowIfCancellationRequested();
            using var storage = NewDisposeScope();
            var shape = new MatrixShape(m, k, n);
            var weight = randn(n, k).mul_(1 / Math.Sqrt(k));
            var bias = randn(n).mul_(0.1);
            var input = randn(2, m / 2, k);
            var reference = F.linear(input, weight, bias);
            static double Error(Tensor actual, Tensor expected)
            {
                if (!actual.shape.SequenceEqual(expected.shape)) throw new InvalidDataException("Incorrect output shape.");
                using var scope = NewDisposeScope();
                double error = (actual - expected).norm().item<float>() / expected.norm().item<float>();
                if (!double.IsFinite(error) || error > 1e-5) throw new InvalidDataException($"Relative error {error}.");
                return error;
            }

            var times = new List<double>[] { [], [], [] };
            double numericalError;
            using (var prepared = new WinogradWeights(weight))
            {
                using (NewDisposeScope()) numericalError = Error(prepared.Multiply(input, bias), reference);
                for (int pass = -2; pass < 5; pass++)
                for (int nTest = 0; nTest < 2; nTest++)
                {
                    int variant = (pass + 2 + nTest) % 2;
                    using var step = NewDisposeScope();
                    long start = Stopwatch.GetTimestamp();
                    _ = variant == 0 ? F.linear(input, weight, bias) : prepared.Multiply(input, bias);
                    if (pass >= 0) times[variant].Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }

            using var engine = new AdaptiveMatrix(shape.TrialBytes);
            for (int i = 0; i < 18; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var step = NewDisposeScope();
                long start = Stopwatch.GetTimestamp();
                bool measuring = engine.SelectedCount == 0;
                var result = engine.Linear(input, weight, bias);
                if (i >= 13) times[2].Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (measuring && (engine.FastCalls != 0 || !result.allclose(reference, 0, 0) || engine.RetainedBytes != 0))
                    throw new InvalidOperationException("A matrix trial modified the output or retained unselected weights.");
                Error(result, reference);
            }
            if (shape.WorthMeasuring != (engine.Trials > 0) || engine.MaximumBytes > shape.TrialBytes ||
                engine.SelectedCount == 0 && engine.RetainedBytes != 0)
                throw new InvalidOperationException("Bad workspace or candidate choice.");
            var medians = times.Select(t => t.Order().ElementAt(t.Count / 2)).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                threads, m, k, n, numericalError, shape.WorthMeasuring, engine.Trials, engine.FastCalls, engine.SelectedCount,
                engine.MaximumBytes, engine.RetainedBytes, baselineMs = medians[0], winogradMs = medians[1], selectedMs = medians[2]
            }));
        }
    }

    private static void ValidateChoice()
    {
        static void Test(long[] timings, bool select)
        {
            var choice = new KernelChoice();
            foreach (long elapsed in timings) choice.Register(elapsed);
            if (!choice.Decided || choice.Selected != select || choice.Begin(out var start) != select || start != 0)
                throw new InvalidOperationException("Timing policy failed.");
        }
        Test([120, 400, 80, 100, 100, 80, 90, 110, 110, 180, 90, 100], true);
        Test([120, 400, 151, 100, 100, 140], false);
        Test([120, 400, 99, 100, 100, 99, 99, 100, 100, 99, 99, 100], false);
    }

    private static void ValidateFallback()
    {
        using var scope = NewDisposeScope();
        var input = randn(512, 512);
        var weight = randn(1024, 512);
        var shape = new MatrixShape(512, 512, 1024);
        var reference = F.linear(input, weight);
        using var strict = new AdaptiveMatrix(shape.TrialBytes, 1e-18);
        using var small = new AdaptiveMatrix(shape.TrialBytes - 1);
        for (int i = 0; i < 5; i++)
        {
            using var pass = NewDisposeScope();
            if (!strict.Linear(input, weight).allclose(reference, 0, 0) || !small.Linear(input, weight).allclose(reference, 0, 0))
                throw new InvalidOperationException("Accuracy or memory fallback changed a result.");
            var odd = input.narrow(0, 0, 511);
            if (!small.Linear(odd, weight).allclose(F.linear(odd, weight), 0, 0))
                throw new InvalidOperationException("Odd product changed.");
        }
        if (strict.Trials != 1 || strict.FastCalls != 0 || strict.RetainedBytes != 0 || small.Trials != 0)
            throw new InvalidOperationException("The budget or accuracy guard did not reject a candidate.");
    }
}
