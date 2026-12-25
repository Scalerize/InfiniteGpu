using System.Diagnostics;
using InfiniteGPU.Pipelines.Diffusion;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static void Shortcuts(CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        using var random = new Generator(392, CPU);
        int count = 0;
        foreach (var type in new[] { ScalarType.Float32, ScalarType.Float64 })
        foreach (bool transposedInput in new[] { false, true })
        foreach (bool transposedOutput in new[] { false, true })
        foreach (var (time, input, output) in new[]
        {
            (1, 16, 8), (2, 8, 8), (1, 8, 8), (2, 8, 16), (2, 8, 1),
            (1, 8, 2), (2, 8, 4), (2, 8, 6), (1, 4, 3), (2, 4, 7)
        })
        foreach (int frames in new[] { 1, 3 })
        {
            using var batch = NewDisposeScope();
            int length = 1 + (frames - 1) * time;
            var source = randn([2, frames, input, 5, 7], dtype: type, generator: random).transpose(1, 2);
            var target = randn([2, length, output, 10, 14], dtype: type, generator: random).transpose(1, 2);
            if (!transposedInput) source = source.contiguous();
            if (!transposedOutput) target = target.contiguous();
            var expected = target + Duplicate(source, output, time);
            VolumeShortcut.Add(target, source, time, ct);
            if (!expected.contiguous().bytes.SequenceEqual(target.contiguous().bytes))
                throw new InvalidDataException("A video shortcut changed the temporal or spatial interleave.");
            ++count;
        }
        try
        {
            VolumeShortcut.Add(zeros([1L, 2, 1, 6, 8]), zeros([1L, 3, 1, 3, 4]), 2, ct);
            throw new InvalidOperationException("Accepted inconsistent shortcut dimensions.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine($"PASS {count} video shortcuts, zero changed bytes.");
    }

    private static Tensor Duplicate(Tensor skip, long channels, int time)
    {
        long repetitions = channels * time * 4 / skip.size(1);
        long b = skip.size(0), f = skip.size(2), h = skip.size(3), w = skip.size(4);
        var expanded = skip.repeat_interleave(repetitions, 1)
            .reshape(b, channels, time, 2, 2, f, h, w).permute(0, 1, 5, 2, 6, 3, 7, 4)
            .reshape(b, channels, f * time, h * 2, w * 2);
        return expanded.narrow(2, time - 1, (f - 1) * time + 1);
    }

    private static void ProfileShortcut(bool compact, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        using var inference = inference_mode();
        using var process = Process.GetCurrentProcess();
        var input = ones([1L, 32, 9, 64, 64]);
        var output = zeros([1L, 17, 16, 128, 128]).transpose(1, 2);
        long initial = process.WorkingSet64;
        var times = new double[11];
        for (int i = 0; i < times.Length; ++i)
        {
            using var pass = NewDisposeScope();
            long start = Stopwatch.GetTimestamp();
            if (compact) VolumeShortcut.Add(output, input, 2, ct);
            else output.add_(Duplicate(input, 16, 2));
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        if (output.min().item<float>() != times.Length || output.max().item<float>() != times.Length)
            throw new InvalidDataException("Incorrect residual values.");
        process.Refresh();
        var warm = times[1..];
        Array.Sort(warm);
        Console.WriteLine($"Shortcut compact={compact}, cold={times[0]:F3}ms, warm p50={warm[4]:F3}ms, " +
            $"warm p95={warm[9]:F3}ms, initial={initial / (double)MiB:F1} MiB, " +
            $"peak={process.PeakWorkingSet64 / (double)MiB:F1} MiB.");
    }
}
