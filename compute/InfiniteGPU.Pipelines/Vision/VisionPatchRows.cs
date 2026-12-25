using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Visit spatial merge blocks in raster order and project a bounded number of patch rows.</summary>
internal static class VisionPatchRows
{
    internal static HybridVisionFrame Embed(StageContext stage, IVisionPatches model, Tensor pixels,
        HybridVisionGrid grid, int widthOut, Func<Tensor, Tensor> project)
    {
        int patch = model.PatchSize, merge = model.Merge;
        int height = grid.Height / merge, width = grid.Width / merge;
        if (pixels.dtype != ScalarType.Float32 || !pixels.shape.AsSpan().SequenceEqual([
            (long)model.TemporalPatchSize, model.Channels, grid.Height * patch, grid.Width * patch]))
            throw new InvalidDataException("Invalid patch source geometry.");

        using var scope = NewDisposeScope();
        // Keep the entire grid as a view. Only the current tile is copied into contiguous C,T,Y,X rows.
        var view = pixels.view(model.TemporalPatchSize, model.Channels, height, merge, patch, width, merge, patch)
            .permute(2, 5, 3, 6, 1, 0, 4, 7);
        var output = empty([grid.Rows, widthOut], ScalarType.Float32);
        int groups = Math.Max(1, stage.Limits.PrefillChunkTokens / merge / merge);
        int vertical = Math.Max(1, groups / width);
        int horizontal = Math.Min(width, groups);
        for (int y = 0; y < height; y += vertical)
        {
            for (int x = 0; x < width; x += horizontal)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var tile = NewDisposeScope();
                int rows = Math.Min(vertical, height - y), columns = Math.Min(horizontal, width - x);
                int start = (y * width + x) * merge * merge;
                var patches = view.narrow(0, y, rows).narrow(1, x, columns).reshape(-1, model.PatchWidth);
                var embedded = project(patches);
                output.narrow(0, start, embedded.size(0)).copy_(embedded);
            }
        }
        return new(output.MoveToOuterDisposeScope(), grid);
    }
}
