using System.Diagnostics;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Inspect a captured suffix spanning volume upsampling, point features and
/// binary export. Compute alternative layouts on identical activations without mutating
/// either the checkpoint or its recorded output.</summary>
internal static class LiToReplay
{
    private const double MiB = 1 << 20;

    internal static void Run(string directory, int index, int? compare)
    {
        var (work, model, request, limits, plan, spatial) = SpatialCapture.Open(directory, index);
        var config = spatial.Decoder;
        int first = plan.First - spatial.DecoderStart;
        if (plan.StreamFromBytes != 0 || first < config.VoxelBlocks ||
            first >= config.PointStart || first + plan.Count != config.BlockCount ||
            compare is <= 0 || compare > config.PointBlocks) throw new InvalidDataException("Expected a volume-to-points suffix.");
        long baseline = Tensor.TotalCount;
        set_num_threads(request.Threads);
        var archive = new SafeTensorArchive(model);
        var temporary = Directory.CreateTempSubdirectory("InfiniteGPU-PointReplay-");
        try
        {
            using var matrix = plan.MatrixWorkspaceBytes == 0 ? null :
                new AdaptiveMatrix(plan.MatrixWorkspaceBytes, limits.MatrixRelativeTolerance);
            using var weights = new ModelWeights(archive, default, matrix: matrix);
            using var scope = NewDisposeScope();
            using var inference = inference_mode();
            var stage = new StageContext(work, model, weights, request.Parameters, limits, default);
            using var input = new ActivationStream(stage, false);
            var frame = input.Read(2);
            input.ExpectEnd();
            var latent = frame[0];
            var state = frame[1];
            int tile = limits.PrefillChunkTokens;
            var watch = Stopwatch.StartNew();
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            using (var component = weights.Component(LiToConfiguration.Volume[..^1]))
            {
                var volume = new LiToVolume(component, config, tile, default, "");
                for (int i = first; i < config.PointStart; ++i)
                    Measure($"Volume {i}", () =>
                    {
                        var next = volume.Transform(state, i - config.VoxelBlocks);
                        state.Dispose();
                        state = next;
                    });
            }
            int count = checked((int)state.numel());
            if (count < 1 || count > config.CellLimit(limits.MaxOutputMiB))
                throw new InvalidDataException("Invalid occupancy.");
            Console.WriteLine($"Volume released before point weights, {count} cells.");
            using var points = weights.Component(LiToConfiguration.Point[..^1]);
            var network = new LiToPerceiver(points, config, tile, default, "");
            var centres = LiToWindowPlan.Centres(config.GridSize, count, state);
            var windows = new LiToWindowPlan[Math.Min(config.PointSelfLayers, 2)];
            for (int i = 0; i < windows.Length; ++i)
                windows[i] = new(centres, config.WindowSize, i != 0, network.Tiles.Point);
            Measure("Point queries", () => state = network.PointQueries(centres));
            for (int block = 0; block < (compare ?? config.PointBlocks); ++block)
            {
                using var layer = NewDisposeScope();
                if (compare.HasValue)
                {
                    var reference = state.clone();
                    Measure($"Cross {block} direct", () => network.Cross(reference, latent, block, true, groupHeads: false));
                    Measure($"Cross {block} grouped", () => network.Cross(state, latent, block, true));
                    float difference = (state - reference).abs().max().item<float>();
                    Console.WriteLine($"Maximum cross-attention difference {difference:E4}.");
                    if (!float.IsFinite(difference) || difference > 1e-4f)
                        throw new InvalidDataException("Cross-attention outside precision bound.");
                }
                else Measure($"Cross {block}", () => network.Cross(state, latent, block, true));
                for (int i = 0; i < config.PointSelfLayers; ++i)
                    Measure($"Window {block}.{i}", () => network.Self(state, block, i, windows[i % windows.Length]));
            }
            if (!compare.HasValue)
            {
                var output = stage with { Directory = temporary.FullName };
                var ply = new LiToPly(output, config, network);
                Measure("PLY export", () => ply.Write(centres, state));
                using var result = File.OpenRead(output.OutputPath);
                var hash = SHA256.HashData(result);
                if (!hash.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(work, "expected.ply.sha256"))))
                    throw new InvalidDataException($"PLY changed: {Convert.ToHexString(hash)}.");
                Console.WriteLine($"PASS {result.Length} bytes, PLY {Convert.ToHexString(hash)}.");
            }
            process.Refresh();
            Console.WriteLine($"Total {watch.Elapsed.TotalSeconds:F3}s, CPU {(process.TotalProcessorTime - cpu).TotalSeconds:F3}s, " +
                $"peak commit {process.PeakPagedMemorySize64 / MiB:F1} MiB vs {plan.MemoryBytes / MiB:F1} MiB, " +
                $"matrix trials {matrix?.Trials}, selected {matrix?.SelectedCount}, calls {matrix?.FastCalls}.");
            if (process.PeakPagedMemorySize64 > plan.MemoryBytes) throw new InvalidDataException("Stage exceeded planned memory.");

            void Measure(string name, Action operation)
            {
                var elapsed = watch.Elapsed;
                operation();
                process.Refresh();
                Console.WriteLine($"{name} {(watch.Elapsed - elapsed).TotalSeconds:F3}s, " +
                    $"working set {process.WorkingSet64 / MiB:F1} MiB, peak commit {process.PeakPagedMemorySize64 / MiB:F1} MiB.");
            }
        }
        finally { temporary.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("Point replay retained tensors.");
    }
}
