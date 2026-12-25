using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static class HybridVisionChecks
{
    private sealed record Projected(HybridVisionGrid Grid, float[] Values);

    internal static void Run()
    {
        set_num_threads(1);
        long baseline = Tensor.TotalCount;
        using var inference = inference_mode();
        var directory = Directory.CreateTempSubdirectory("InfiniteGPU-Axial-");
        try
        {
            using var scope = NewDisposeScope();
            var fixture = new HybridVisionFixture(directory.FullName);
            VerifyBounds(fixture.Model);
            Compare(directory.FullName, fixture, false);
            Compare(directory.FullName, fixture, true);
        }
        finally { directory.Delete(true); }
        Require(Tensor.TotalCount == baseline, "Vision encoder retained tensors.");
    }

    private static void Compare(string path, HybridVisionFixture fixture, bool video)
    {
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 3, MaxImageSide = 96 };
        var shape = fixture.Model;
        var job = new PipelineJob("test/axial", "", video ? "video-text-to-text" : "image-text-to-text", 0,
            [], [], 1, PipelineBundle.Runtime, limits);
        StageContext Context(ModelWeights weights, PipelinePartition? partition = null) =>
            new(path, path, weights, new PipelineParameters(job, [], partition), limits, CancellationToken.None);
        fixture.Materialize(path);
        var reference = new List<Projected>();
        using (var weights = new ModelWeights(new SafeTensorArchive(path), CancellationToken.None))
        {
            var stage = Context(weights);
            var encoder = new HybridVisionEncoder(stage, shape);
            if (!video) CheckOrder(stage, shape);
            encoder.Embed(video, frame =>
            {
                var state = encoder.Transform(frame, new(0, shape.Encoder.Layers));
                var projected = encoder.Project(state);
                Require(isfinite(projected).all().item<bool>(), "Invalid visual projection.");
                reference.Add(new(frame.Grid, Neural.Floats(projected)));
            });
        }
        if (video)
        {
            Require(reference.Select(t => t.Grid.Tenths).SequenceEqual([2, 12, 19]),
                "Incorrect timestamps for an odd number of sampled frames.");
            Require(reference.All(t => t.Grid is { Height: 8, Width: 8, Count: 3 }), "Unexpected video grid.");
        }
        else Require(reference is [{ Grid: { Height: 8, Width: 12, Count: 1, Tenths: -1 } }], "Unexpected photo grid.");

        var limitsByGrid = shape.MaxGrid(video, limits.MaxImagePixels, limits.MaxImageSide, limits.MaxVideoFrames);
        var stages = Enumerable.Range(0, shape.Blocks).Select(i => new PipelineStage(i, 1, 0, 0)).ToArray();
        long downloaded = 0, transferred = 0;
        float maxError = 0;
        for (int i = 0; i < shape.Blocks; ++i)
        {
            using var batch = NewDisposeScope();
            fixture.Materialize(path, i);
            var archive = new SafeTensorArchive(path);
            Require(archive.Tensors.Count > 0 && archive.Tensors.All(t => shape.BlockOf(t.Name) == i),
                "A visual stage loaded unrelated weights.");
            downloaded += archive.Tensors.Sum(t => t.Length);
            using var weights = new ModelWeights(archive, CancellationToken.None);
            var stage = Context(weights, new(stages, i));
            var encoder = new HybridVisionEncoder(stage, shape);
            using (var output = stage.Last ? null : new ActivationStream(stage, true))
            {
                if (stage.First)
                    encoder.Embed(video, frame => output!.Write(frame.Features, frame.Grid.Pack()));
                else
                {
                    using var input = new ActivationStream(stage, false);
                    int index = 0;
                    while (!input.End)
                    {
                        using var tile = NewDisposeScope();
                        var tensors = input.Read(2);
                        var grid = HybridVisionGrid.Read(tensors[1]);
                        Require(grid.Index == index && grid == reference[index].Grid, "Reordered group or invalid timestamp.");
                        var frame = new HybridVisionFrame(tensors[0], grid);
                        if (!stage.Last) output!.Write(encoder.Transform(frame, new(i - 1, 1)).Features, tensors[1]);
                        else
                        {
                            var projected = encoder.Project(frame);
                            var values = Neural.Floats(projected);
                            var expected = reference[index].Values;
                            Require(values.Length == expected.Length, "Invalid projected dimensions.");
                            for (int j = 0; j < values.Length; j++)
                                maxError = Math.Max(maxError, Math.Abs(expected[j] - values[j]));
                            Require(maxError <= 1e-5f, $"Stage boundary changed a projected patch by {maxError:E4}.");
                        }
                        ++index;
                    }
                    Require(index == reference.Count, "Missing visual group.");
                }
            }
            if (stage.Last) continue;
            long bytes = new FileInfo(stage.OutputPath).Length;
            Require(bytes <= shape.TransferBytes(i, limitsByGrid), "Visual transfer underestimated.");
            transferred += bytes;
            File.Move(stage.OutputPath, stage.InputPath, true);
        }
        Require(downloaded == fixture.Bytes, "Repeated visual weights.");
        Console.WriteLine($"PASS {(video ? "video" : "image")}, {shape.Blocks} blocks, {reference.Count} {(reference.Count == 1 ? "group" : "groups")}, " +
            $"{downloaded} B weights, {transferred} B activations, max projection error {maxError:E4}.");
    }

    private static void CheckOrder(StageContext stage, HybridVisionGeometry model)
    {
        using var scope = NewDisposeScope();
        var grid = new HybridVisionGrid(6, 8, 0, 1, -1);
        int p = model.PatchSize, m = model.Merge;
        int height = grid.Height * p, width = grid.Width * p;
        int n = grid.Rows * model.PatchWidth;
        var pixels = arange(n, dtype: ScalarType.Float32).sin().view(model.TemporalPatchSize, model.Channels, height, width);
        var values = MemoryMarshal.Cast<byte, float>(pixels.bytes);
        var patches = new float[n];
        int cursor = 0;
        for (int top = 0; top < grid.Height; top += m)
        for (int left = 0; left < grid.Width; left += m)
        for (int row = top; row < top + m; ++row)
        for (int col = left; col < left + m; ++col)
        for (int c = 0; c < model.Channels; ++c)
        for (int t = 0; t < model.TemporalPatchSize; ++t)
        for (int y = 0; y < p; ++y)
        for (int x = 0; x < p; ++x)
            patches[cursor++] = values[((t * model.Channels + c) * height + row * p + y) * width + col * p + x];

        var weights = stage.Weights;
        var raw = weights.Linear(tensor(patches).view(grid.Rows, model.PatchWidth), "model.vision_tower.patchifier");
        var expected = raw / (raw.square().mean([1], keepdim: true) + model.Encoder.Epsilon).sqrt()
            * weights["model.vision_tower.embedding_norm.weight"];
        const string prefix = "model.multi_modal_projector.";
        var normalized = weights.Norm(expected, prefix + "layer_norm", model.LayerNormEpsilon).view(-1, model.MergedWidth);
        var reference = weights.Linear(weights.Linear(normalized, prefix + "linear_1").gelu(), prefix + "linear_2");
        foreach (int tile in new[] { 1, 7, 19, grid.Rows })
        {
            var request = stage with { Limits = stage.Limits with { PrefillChunkTokens = tile } };
            var encoder = new HybridVisionEncoder(request, model);
            var frame = encoder.Embed(pixels, grid);
            Require((frame.Features - expected).abs().max().item<float>() < 1e-5, "Incorrect patch order.");
            Require((encoder.Project(frame) - reference).abs().max().item<float>() < 1e-5, "Incorrect spatial merge.");
        }
        Console.WriteLine("PASS scalar patch order and dense projection for 4 tile sizes.");
    }

    private static void VerifyBounds(HybridVisionGeometry model)
    {
        foreach (bool cap in new[] { false, true })
        {
            var sampler = model.Video with { CapPixelsPerFrame = cap, MaxVideoTokens = 10 };
            var geometry = model with { Video = sampler };
            var bounds = geometry.MaxGrid(true, 65000, 96, 24);
            for (int frames = 1; frames <= 24; ++frames)
            foreach (var (h, w) in new[] { (1, 64), (43, 175), (96, 512), (46, 2), (267, 137) })
            {
                var (height, width) = sampler.Resize(h, w, frames, model.Factor, model.TemporalPatchSize, 65000, 96);
                int rows = height * width / model.PatchSize / model.PatchSize;
                int groups = 1 + (frames - 1) / model.TemporalPatchSize;
                Require(height % model.Factor == 0 && width % model.Factor == 0 && Math.Max(height, width) <= 96 &&
                    rows <= bounds.GroupRows && (long)rows * groups <= bounds.TotalRows, "Unexpected visual budget.");
            }
        }
        using var metadata = tensor(new[] { 1, 2, 0, 2, -1 });
        try { HybridVisionGrid.Read(metadata); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Malformed photo timeline was accepted.");
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }
}
