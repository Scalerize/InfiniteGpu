using System.Diagnostics;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

internal static class CpuStorageChecks
{
    internal static void Measure(int kib, int matrices, bool exact)
    {
        set_num_threads(1);
        using var frozen = no_grad();
        using var process = Process.GetCurrentProcess();
        using var warm = zeros(128, dtype: ScalarType.Float32, device: CPU);
        long baseline = CpuStorage.LiveBytes;
        long current = process.PrivateMemorySize64;
        long resident;
        var watch = Stopwatch.StartNew();
        using (var scope = NewDisposeScope())
        {
            long count = kib * 1024L / sizeof(float);
            for (int i = 0; i < matrices; i++)
            {
                var weight = exact ? CpuStorage.Empty([count], ScalarType.Float32) : empty(count, ScalarType.Float32, CPU);
                weight.narrow(0, 0, 1).fill_(i);
                weight.narrow(0, count - 1, 1).fill_(i);
            }
            process.Refresh();
            resident = process.PrivateMemorySize64;
        }
        process.Refresh();
        if (CpuStorage.LiveBytes != baseline) throw new InvalidDataException("A weight allocation leaked.");
        Console.WriteLine($"PASS {matrices}x{kib} KiB exact={exact} logical={matrices * kib / 1024d:F2} " +
            $"resident={(resident - current) / 1048576d:F2} released={(resident - process.PrivateMemorySize64) / 1048576d:F2} " +
            $"MiB elapsed={watch.Elapsed.TotalMilliseconds:F3}ms.");
    }

    internal static void Verify()
    {
        set_num_threads(1);
        using var frozen = no_grad();
        long baseline = CpuStorage.LiveBytes;
        long count = Tensor.TotalCount;
        foreach (var type in new[] { ScalarType.Float32, ScalarType.BFloat16, ScalarType.Float16 })
        {
            long bytes = 2L * 1031 * 32 * (type == ScalarType.Float32 ? 4 : 2);
            using (var scope = NewDisposeScope())
            {
                var cache = CpuStorage.Empty([2, 1031, 32], type);
                if (CpuStorage.LiveBytes != baseline + bytes || cache.dtype != type ||
                    cache.shape is not [2, 1031, 32] || !cache.is_contiguous())
                    throw new InvalidDataException("A native cache was copied or reshaped.");
                cache.fill_(.25);
                var view = cache.narrow(1, 29, 33);
                var alias = view.transpose(0, 1);
                cache.Dispose();
                view.Dispose();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                if (CpuStorage.LiveBytes != baseline + bytes ||
                    alias.sum().to_type(ScalarType.Float32).item<float>() != 528)
                    throw new InvalidDataException("A cache view lost its allocation.");
                alias.fill_(2);
            }
            if (CpuStorage.LiveBytes != baseline) throw new InvalidDataException("The last view leaked native storage.");
            using var cancel = new CancellationTokenSource();
            try
            {
                using var scope = NewDisposeScope();
                var cache = CpuStorage.Empty([2, 1031, 32], type);
                _ = cache.narrow(0, 1, 1);
                cancel.Cancel();
                cancel.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            if (CpuStorage.LiveBytes != baseline) throw new InvalidDataException("A cancelled scope leaked its cache.");
            Console.WriteLine($"PASS {type} views, forced GC, cancellation and release.");
        }
        try { _ = CpuStorage.Empty([long.MaxValue, 4], ScalarType.Float32); }
        catch (OverflowException)
        {
            if (CpuStorage.LiveBytes == baseline && Tensor.TotalCount == count) return;
        }
        throw new InvalidDataException("An allocation survived a failed cache creation.");
    }
}
