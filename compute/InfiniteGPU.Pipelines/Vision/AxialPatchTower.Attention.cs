using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial class AxialPatchTower
{
    private Tensor Attention(Tensor hidden, string root, AxialRotation rotation, HybridVisionGrid grid, bool local)
    {
        using var scope = NewDisposeScope();
        var input = _weights.Norm(hidden, root + "norm1", tower.LayerNormEps);
        string name = root + "attn.";
        int side = local ? tower.PosEmbWidth : 0;
        var output = empty_like(input);
        var attention = new AxialAttention(stage, tower.NumAttentionHeads);
        if (side == 0 || grid.Height <= side && grid.Width <= side)
            attention.Attend(input, output, rotation, name);
        else
        {
            // The input stays in raster order. No layer-wide permutation or quadratic
            // attention mask is necessary, even for an incomplete right or bottom window.
            var source = input.view(grid.Height, grid.Width, tower.HiddenSize);
            var target = output.view(grid.Height, grid.Width, tower.HiddenSize);
            for (int y = 0; y < grid.Height; y += side)
            for (int x = 0; x < grid.Width; x += side)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var window = NewDisposeScope();
                int rows = Math.Min(side, grid.Height - y), columns = Math.Min(side, grid.Width - x);
                var values = source.narrow(0, y, rows).narrow(1, x, columns).reshape(rows * columns, tower.HiddenSize);
                var destination = target.narrow(0, y, rows).narrow(1, x, columns);
                attention.Attend(values, destination, rotation.Window(y, x, rows, columns, grid.Width), name);
            }
        }
        return _weights.Linear(output, name + "proj").add_(hidden).MoveToOuterDisposeScope();
    }
}
