using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal static class DepthPlacementScenarios
{
    internal static void Verify()
    {
        const long mib = 1L << 20;
        const int pixels = 256 * 256;
        const string task = "depth-estimation";
        var grid = new AxialImageGeometry("backbone.", "backbone.encoder.layer.", 256, 256, 8, 8, 128,
            512, 8, 4, 2, 1, ImageFeedForward.Dense, true, true, false, false, [1, 2, 4], true,
            new(32, 32, true), null);
        var depth = new DepthGeometry(8, 3, 16, 4)
        {
            Backbone = grid, ProjectionWidths = [8, 16, 32], Upsampling = [2, 1, 1],
            ProjectionChannels = 8, LastFusion = 2
        };
        var model = new PipelineNetwork(PipelineFamily.Vision, grid.Layers, grid.Channels, grid.Expansion,
            grid.Heads, grid.Tokens, Depth: depth);
        var blocks = Enumerable.Repeat(new BlockFootprint(4 * mib, 4 * mib), model.Blocks).ToArray();
        var bundle = new PipelineBundle("local/depth", "pinned", task, "depth_anything", "test", [])
        {
            Network = model, Program = new("depth_anything", [task]), Layout = new(model, blocks, default, 1024)
        };
        var template = new TemplateDefinition("huggingface", bundle.Repository, [], [], Pipeline: task, WorkerCount: model.Blocks);
        var inputs = new BoundInputs([[]], 64 * 1024, pixels);
        var limits = new PipelineLimits
        {
            PrefillChunkTokens = 1024, DepthInputPixels = pixels, MaxImageSide = 256,
            MaxActivationMiB = 4, MatrixWorkspaceMiB = 0, AllocationMarginPercent = 0
        };
        PipelineSchedule Place(int memory, int maxActivation = 4)
        {
            PipelineDevice Host(int size) => new(Guid.NewGuid(), size * mib, 20L << 30, 30, 500, 2, true);
            return PipelineSchedule.Create(template, inputs, bundle, limits with { MaxActivationMiB = maxActivation },
                [Host(memory), Host(memory - 8)]);
        }

        long map = (long)grid.Tokens * grid.Channels * sizeof(float);
        Require(depth.TransferBytes(1, pixels) == 41 + 20 + map);
        Require(depth.TransferBytes(2, pixels) == 41 + 2 * (20 + map));
        Require(depth.TransferBytes(4, pixels) == 41 + 3 * (20 + map));
        Require(depth.TransferBytes(5, pixels) == 0);
        var generous = Place(512);
        var constrained = Place(304);
        Require(generous.ExecutionLimits.PrefillChunkTokens == limits.PrefillChunkTokens);
        int tile = constrained.ExecutionLimits.PrefillChunkTokens;
        Require(tile > 0 && tile < limits.PrefillChunkTokens && constrained.PeakBytes <= 304 * mib);
        var measured = depth.Workspace(model, pixels, pixels, inputs.MaxBinaryBytes, tile, limits.MaxImageSide);
        Require(measured[2] - measured[1] == map && measured[3] - measured[2] == map && measured[3] == measured[4]);
        Require(constrained.Stages.Length == blocks.Length && constrained.MaxWindows == 1);
        // The second retained map crosses 1 MiB. Keep every subsequent layer and
        // the depth head together while leaving the first two cuts available.
        var bounded = Place(512, 1);
        Require(bounded.Stages is [{ First: 0, Count: 1 }, { First: 1, Count: 1 }, { First: 2, Count: 4 }]);
        foreach (var stage in bounded.Stages)
            Require(depth.TransferBytes(stage.First + stage.Count - 1, pixels) <= mib);
        Require(depth.TransferBytes(2, pixels) > mib && bounded.PeakBytes <= 512 * mib);
        Console.WriteLine($"PASS depth planning, tile {limits.PrefillChunkTokens} to {tile}, " +
            $"{constrained.Stages.Length} stages, {bounded.Stages.Length} under the 1 MiB transport ceiling.");
    }
}
