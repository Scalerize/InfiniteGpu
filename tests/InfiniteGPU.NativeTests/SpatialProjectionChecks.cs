using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

/// <summary>Locate rounding effects within the first assigned image layer of a real capture.</summary>
internal static class SpatialProjectionChecks
{
    internal static void Verify(string recording, int index, CancellationToken ct)
    {
        var (work, model, request, limits, plan, spatial) = SpatialCapture.Open(recording, index);
        var image = spatial.Image;
        var grid = image.Grid(spatial.Expansion) ?? throw new InvalidDataException("A bound image grid is required.");
        var names = grid.Projections;
        if (grid.Gated || grid.Rotary || plan.First <= 0 || plan.First > image.NumHiddenLayers)
            throw new InvalidDataException("Expected an interior learned-grid attention layer with a dense MLP.");
        string prefix = $"{grid.Stack}{plan.First - 1}.";
        string attention = prefix + "attention.";
        string query = attention + names.Query, key = attention + names.Key, value = attention + names.Value;
        string output = attention + names.Output;
        set_num_threads(request.Threads);
        using var root = NewDisposeScope();
        using var inference = inference_mode();
        using var weights = new ModelWeights(new SafeTensorArchive(model), ct);
        using var section = weights.Section(prefix);
        var context = new StageContext(work, model, section, request.Parameters, limits, ct);
        var vision = VisionConfiguration.FromGrid(grid, image.LayerNormEps, image.HiddenAct);
        var (_, state) = new VisionLevels(context, vision, true).Resume(grid.Tokens,
            ActivationLimit.Floats(3, grid.Tokens, grid.Channels));
        var normalized = section.Norm(state, prefix + "norm1", image.LayerNormEps);
        var (q, k, v) = section.Triple(normalized, query, key, value);
        var attended = Neural.AttentionRows(q, k, v, grid.Heads, limits.PrefillChunkTokens, ct);
        var projected = section.Linear(attended, output);
        var after = section.Norm(projected, prefix + "norm2", image.LayerNormEps);
        Tensor Expand(Tensor x, long _) => Neural.Activate(section.Linear(x, prefix + "mlp." + names.Expand), image.HiddenAct);
        Tensor Contract(Tensor x) => section.Linear(x, prefix + "mlp." + names.Contract);
        Tensor Mlp(Tensor x, long first) => Contract(Expand(x, first));
        var expanded = Expand(after, 0);
        var dense = Neural.TransformRows(after, limits.PrefillChunkTokens, ct, Mlp);
        foreach (int tile in new[] { 1, grid.Heads / 2 }.Distinct())
        {
            var group = HeadGroupPlan.ForImage(grid.Tokens, grid.Channels, grid.Heads, grid.Expansion, tile);
            if (group.Count == 0) continue;
            using var batch = NewDisposeScope();
            int columns = tile * grid.Channels / grid.Heads;
            int rows = group.DenseRows(grid.Tokens, grid.Channels, grid.Expansion, tile, 11);
            float deltaQ = Error(q.narrow(2, 0, columns), section.ProjectRows(normalized, query, 0, columns));
            var y = ProjectedHeads.Apply(section, normalized, query, key, value, grid.Heads, group, ct);
            Console.WriteLine($"Heads {group.Count}/{grid.Heads}, rows {rows}, Q {deltaQ:E5}, attention {Error(attended, y):E5}.");
            foreach (int step in new[] { rows, 32, 64, 128, 192, limits.PrefillChunkTokens }
                .Select(x => Math.Min(grid.Tokens, x)).Distinct())
            {
                using var scope = NewDisposeScope();
                var part = ProjectedHeads.Project(section, attended.clone(), output, step, ct);
                var expand = Expand(after.narrow(1, 0, step), 0);
                var final = Neural.TransformRows(after, step, ct, Mlp);
                Console.WriteLine($"  Rows {step}, output {Error(projected, part):E5}, " +
                    $"expansion {Error(expanded.narrow(1, 0, step), expand):E5}, MLP {Error(dense, final):E5}.");
            }
        }

        static float Error(Tensor reference, Tensor value)
        {
            using var scope = NewDisposeScope();
            float difference = (value - reference).abs().max().item<float>();
            if (!float.IsFinite(difference) || difference > 1e-4f)
                throw new InvalidDataException($"Operation error {difference:E5}.");
            return difference;
        }
    }
}
