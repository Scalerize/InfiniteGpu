using System.Diagnostics;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

internal static class ConvolutionChecks
{
    internal static void Verify(int threads)
    {
        set_num_threads(threads);
        long baseline = Tensor.TotalCount;
        using var frozen = no_grad();
        foreach (var (count, channels, taps, strided) in new[]
        {
            (1, 512, 4, false), (2, 64, 9, true), (7, 64, 1, false), (91, 384, 3, true),
            (1023, 512, 4, false), (128, 8192, 4, true), (64, 4096, 8, false)
        })
        {
            using var scope = NewDisposeScope();
            using var rng = new Generator(3478, CPU);
            Tensor Sample(params long[] shape) => rand(shape, generator: rng) - .5;
            var input = Sample(count, strided ? 2 * channels : channels).narrow(1, 0, channels);
            var prior = Sample(taps - 1, channels);
            var bias = Sample(channels);
            var filter = Sample(channels, taps);
            var history = prior.clone();
            var padded = cat([prior, input], 0);
            if (!CausalConvolution.TryForward(input, filter, bias, history, default, out var direct)) continue;
            if (!CausalConvolution.TryForward(padded, filter, bias, null, default, out var joined))
                throw new InvalidDataException("A padded prefix must be supported.");
            var reference = Native(padded);
            var error = Math.Max((direct - reference).abs().max().item<float>(), (joined - reference).abs().max().item<float>());
            if (!(error <= 1e-5) || taps > 1 && (history - padded.narrow(0, count, taps - 1)).abs().max().item<float>() != 0)
                throw new InvalidDataException($"Changed receptive field {error:E2}.");

            double[] first = new double[11], second = new double[11];
            for (int i = -3; i < first.Length; ++i)
            {
                bool reversed = (i & 1) != 0;
                double left = Elapsed(reversed);
                double right = Elapsed(!reversed);
                if (i >= 0) (first[i], second[i]) = reversed ? (right, left) : (left, right);
            }
            double a = first.Order().ElementAt(5), b = second.Order().ElementAt(5);
            Console.WriteLine($"PASS {count}x{channels} taps {taps} Δ={error:E2} native={a:F3}ms vector={b:F3}ms ratio={a / b:F2}x.");

            Tensor Native(Tensor sequence) => count == 1
                ? (sequence * filter.t()).sum(0, keepdim: true).add_(bias)
                : F.conv1d(sequence.t().unsqueeze(0), filter.unsqueeze(1), bias, groups: channels).squeeze(0).t();

            double Elapsed(bool vectors)
            {
                using var pass = NewDisposeScope();
                history.copy_(prior);
                long start = Stopwatch.GetTimestamp();
                if (vectors) CausalConvolution.TryForward(input, filter, bias, history, default, out _);
                else
                {
                    var all = taps == 1 ? input : cat([history, input], 0);
                    if (taps > 1) history.copy_(all.narrow(0, count, taps - 1));
                    _ = Native(all);
                }
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException($"Leaked {Tensor.TotalCount - baseline} tensors.");
    }
}
