using System.Diagnostics;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

/// <summary>Isolate calls to CPU attention at successive prefix lengths. Each measurement
/// starts in a fresh process. K/V storage and the native runtime are charged before the calls.</summary>
internal static class AttentionMemoryChecks
{
    internal static void Run(string mode, int length, int chunk, int threads, bool reduced)
    {
        bool exact = mode.StartsWith("exact-", StringComparison.Ordinal);
        if (exact) mode = mode[6..];
        if (mode is not ("storage" or "mask" or "plain" or "expanded" or "serial" or "all") || chunk < 2 || chunk > length)
            throw new ArgumentException("Expected storage, mask, plain, expanded, serial or all with a valid chunk size.");
        set_num_threads(threads);
        const int heads = 8, kv = 4, d = 32, groups = heads / kv;
        using var frozen = no_grad();
        using var scope = NewDisposeScope();
        using var rng = new Generator(392, CPU);
        var precision = reduced ? ScalarType.BFloat16 : ScalarType.Float32;
        var shape = new TransformerShape(1, 8, 32, heads, kv, d, 1024, length + 1, false, false, 1e4, 1e-6);
        using var process = Process.GetCurrentProcess();
        var dummy = ones(1, 1, 4, d, precision, CPU);
        _ = F.scaled_dot_product_attention(dummy, dummy, dummy);
        var baseline = Memory();
        Tensor Cache() => exact ? CpuStorage.Empty([kv, length + 1, d], precision) : empty(kv, length + 1, d, precision, CPU);
        var keys = Cache().fill_(.13);
        var firstKey = Memory();
        var values = Cache().fill_(.7);
        var firstValue = Memory();
        var queries = rand([heads, chunk, d], generator: rng, dtype: precision);
        var ready = Memory();
        if (mode == "storage")
        {
            long raw = (long)kv * (length + 1) * d * (reduced ? 2 : 4);
            Console.WriteLine($"PASS {length + 1} exact={exact} raw={MiB(raw):F5} base={MiB(baseline.Current):F2} " +
                $"K={MiB(firstKey.Current - baseline.Current):F2} V={MiB(firstValue.Current - firstKey.Current):F2} " +
                $"Q={MiB(ready.Current - firstValue.Current):F2} MiB.");
            return;
        }
        var watch = Stopwatch.StartNew();
        long worst = 0;
        double checksum = 0;
        int calls = 0;
        for (int first = 0; first < length; first += chunk)
        {
            using var frame = NewDisposeScope();
            int rows = Math.Min(length - first, chunk);
            var rotation = new RotaryTable([1, .9f], queries, first, rows);
            int tile = rotation.AttentionRows;
            int stop = first + rows;
            var q = queries.narrow(1, rows - tile, tile).view(kv, groups, tile, d);
            var k = keys.narrow(1, 0, stop).unsqueeze(1);
            var v = values.narrow(1, 0, stop).unsqueeze(1);
            var before = Memory();
            switch (mode)
            {
                case "mask":
                    break;
                case "plain":
                case "expanded":
                    checksum += F.scaled_dot_product_attention(q, Expand(k), Expand(v), mode == "plain" ? null : rotation.Mask)
                        .sum().to_type(ScalarType.Float32).item<float>();
                    break;
                case "serial":
                    for (int group = 0; group < groups; ++group)
                        checksum += F.scaled_dot_product_attention(q.narrow(1, group, 1), k, v, rotation.Mask)
                            .sum().to_type(ScalarType.Float32).item<float>();
                    break;
                case "all":
                    checksum += DecoderBlock.Attend(queries.narrow(1, 0, rows).view(kv, groups, rows, d),
                        Expand(k), Expand(v), rotation, shape, first, rows, default)
                        .sum().to_type(ScalarType.Float32).item<float>();
                    break;
            }
            calls++;
            var after = Memory();
            if (after.Peak > before.Peak) worst = Math.Max(worst, after.Peak - before.Current);
            if (calls < 5 || calls % 8 == 0 || stop == length)
                Console.WriteLine($"{stop} columns, {tile} rows, before={MiB(before.Current - ready.Current):F2}, " +
                    $"call={MiB(after.Current - before.Current):F2}, peak={MiB(after.Peak):F2}, " +
                    $"managed={MiB(GC.GetGCMemoryInfo().TotalCommittedBytes):F2} MiB.");
        }
        var end = Memory();
        Console.WriteLine($"PASS {mode} {precision} {calls} steps, base={MiB(baseline.Current):F2}, " +
            $"KV+Q={MiB(ready.Current - baseline.Current):F2}, attention peak={MiB(end.Peak - ready.Current):F2}, " +
            $"worst call={MiB(worst):F2}, private={MiB(end.Current):F2}, peak={MiB(end.Peak):F2} MiB, " +
            $"{watch.Elapsed.TotalSeconds:F3}s checksum={checksum:F2}.");

        (long Current, long Peak) Memory()
        {
            process.Refresh();
            return (process.PrivateMemorySize64, process.PeakPagedMemorySize64);
        }

        static double MiB(long bytes) => bytes / 1048576d;
        static Tensor Expand(Tensor x) => x.expand(-1, groups, -1, -1);
    }
}
