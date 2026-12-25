using System.Diagnostics;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal sealed partial class LiToWindowAudit
{
    private void Compare()
    {
        using var random = new Generator(773, CPU);
        var latent = randn([config.NumLatent, config.DimLatent], generator: random);
        var ids = Occupied();
        int n = (int)ids.numel();
        var positions = LiToWindowPlan.Centres(config.GridSize, n, ids);
        var closure = new LiToWindowDependency(positions, config.WindowSize, _limits.PrefillChunkTokens);
        Trial Make(int count, bool halo = true, int interval = int.MaxValue) =>
            new($"{count} {(halo ? "protected" : "naive")} / {Math.Min(interval, config.PointBlocks)} layers",
                Enumerable.Range(0, count).Select(i => new Branch(closure.Plan(i, count, config.PointBlocks,
                    config.PointSelfLayers, halo, interval))).ToArray(), halo, interval);
        Trial[] variants = [Make(1), Make(2, false), Make(2), Make(3), Make(2, interval: 1), Make(3, interval: 1),
            Whole(closure, 2), Whole(closure, 3)];
        long bytes = archive.Tensors.Sum(t => t.Length);
        Console.WriteLine($"Point suffix {config.PointBlocks} blocks, {n} synthetic occupied cells, " +
            $"{archive.Tensors.Count} tensors, {bytes} weight bytes. One CPU thread, branches run sequentially.");

        for (int layer = 0; layer < config.PointBlocks; ++layer)
        {
            using var weights = Open(layer);
            var network = new LiToPerceiver(weights, config, _limits.PrefillChunkTokens, default);
            Warmup(network, positions, latent, layer);
            for (int i = 0; i < variants.Length; ++i)
            {
                var trial = variants[(i + layer) % variants.Length];
                if (trial.Shifted)
                {
                    RunWindows(network, positions, latent, trial, layer);
                    continue;
                }
                bool exchange = trial.ExchangeAfter(layer);
                foreach (var branch in trial.Parts)
                    Update(network, positions, latent, branch, layer, exchange);
                if (exchange) trial.Exchange(layer);
            }
        }

        using var head = Open(config.PointBlocks);
        var full = variants[0].Parts[0];
        using (var scope = NewDisposeScope())
            Body(head, positions.narrow(0, 0, 1), full.State!.narrow(0, 0, 1));
        full.Timer.Start();
        byte[] reference = Body(head, positions, full.State!);
        full.Timer.Stop();
        foreach (var trial in variants)
        {
            double maximum = trial.Parts.Length == 1 ? 0 : Verify(head, trial, positions, reference);
            trial.Report(config, n, maximum);
        }
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"PASS {n * config.Expansion} vertices with 2 and 3 dependency-preserving output groups. " +
            $"Process peak working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
    }

    private double Verify(ModelWeights head, Trial trial, Tensor positions, ReadOnlySpan<byte> reference)
    {
        double maximum = 0;
        int stride = checked(config.Expansion * config.VertexBytes);
        var covered = new bool[reference.Length / stride];
        foreach (var part in trial.Parts)
        {
            part.Timer.Start();
            using var p = LiToWindowDependency.Select(positions, part.Core);
            byte[] data = Body(head, p, part.State!);
            part.Timer.Stop();
            for (int i = 0; i < part.Core.Length; ++i)
            {
                int row = part.Core[i];
                if (covered[row]) throw new InvalidDataException("A vertex was emitted twice.");
                covered[row] = true;
                maximum = Math.Max(maximum, Error(reference.Slice(row * stride, stride), data.AsSpan(i * stride, stride)));
            }
        }
        if (covered.Contains(false)) throw new InvalidDataException("A branch lost vertices.");
        return maximum;
    }

    private Trial Whole(LiToWindowDependency closure, int count)
    {
        int[][] even = closure.WholeWindows(count, false);
        int[][] odd = closure.WholeWindows(count, true);
        int steps = checked(config.PointBlocks * config.PointSelfLayers);
        var parts = new Branch[count];
        for (int i = 0; i < count; ++i)
        {
            var rows = new int[steps + 1][];
            for (int step = 0; step < steps; ++step)
                rows[step] = step % config.PointSelfLayers % 2 == 0 ? even[i] : odd[i];
            rows[^1] = rows[^2];
            parts[i] = new(rows);
        }
        return new($"{count} whole windows", parts, true, 1, true);
    }

    private void RunWindows(LiToPerceiver network, Tensor positions, Tensor latent, Trial trial, int layer)
    {
        for (int j = 0; j < config.PointSelfLayers; ++j)
        {
            int step = layer * config.PointSelfLayers + j;
            foreach (var part in trial.Parts)
            {
                part.Timer.Start();
                using var scope = NewDisposeScope();
                var p = LiToWindowDependency.Select(positions, part.Rows[step]);
                part.State ??= network.PointQueries(p).MoveToOuterDisposeScope();
                network.Step(part.State, latent, layer, j, new(p, config.WindowSize, j % 2 != 0, network.Tiles.Point));
                part.Timer.Stop();
            }
            if (trial.ExchangeAfter(step)) trial.Exchange(step, j + 1 == config.PointSelfLayers);
        }
    }

    private void Warmup(LiToPerceiver network, Tensor positions, Tensor latent, int layer)
    {
        using var scope = NewDisposeScope();
        var point = positions.narrow(0, 0, 1);
        var query = layer == 0 ? network.PointQueries(point) : zeros([1, config.PointWidth], ScalarType.Float32);
        network.Update(query, latent.narrow(0, 0, 1), layer, [new(point, config.WindowSize, false, 1)]);
    }

    private void Update(LiToPerceiver network, Tensor positions, Tensor latent, Branch branch, int layer, bool exchange)
    {
        branch.Timer.Start();
        using var scope = NewDisposeScope();
        var p = LiToWindowDependency.Select(positions, branch.Rows[layer]);
        branch.State ??= network.PointQueries(p).MoveToOuterDisposeScope();
        LiToWindowPlan[] plans = [new(p, config.WindowSize, false, network.Tiles.Point),
            new(p, config.WindowSize, true, network.Tiles.Point)];
        network.Update(branch.State, latent, layer, plans);
        var next = LiToWindowDependency.Trim(branch.State, branch.Rows[layer], exchange ? branch.Core : branch.Rows[layer + 1]);
        if (!ReferenceEquals(branch.State, next)) branch.State = next.MoveToOuterDisposeScope();
        branch.Timer.Stop();
    }
}
