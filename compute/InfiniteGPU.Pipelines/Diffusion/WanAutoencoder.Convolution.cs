using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanAutoencoder
{
    private Tensor Conv(Tensor input, string name, string? norm = null) =>
        weights.Filters(name, input.numel() / input.size(1),
            (kernel, bias) => VideoConvolution.Causal(input, kernel, bias, tile, ct,
                norm == null ? null : source => Norm(source, norm).silu_()));

    private Tensor Expand(Tensor input, string name) =>
        weights.Filters(name, checked(input.numel() / input.size(1) * 4),
            (kernel, bias) => Expand(input, kernel, bias));

    private Tensor Expand(Tensor input, Tensor kernel, Tensor? bias)
    {
        using var scope = NewDisposeScope();
        if (kernel.shape is not [_, _, 3, 3]) throw new InvalidDataException("Invalid video expansion filter.");
        int frames = checked((int)input.size(2)), height = checked((int)input.size(3));
        long width = input.size(4) * 2;
        var slab = VolumeSlab.Select(frames, height, Math.Max(1, tile / 2));
        bool whole = slab.Frames == frames && slab.Rows == height;
        var output = whole ? null : empty([1, kernel.size(0), frames, 2L * height, width], input.dtype);
        for (long f = 0; f < frames; f += slab.Frames)
        for (long y = 0; y < height; y += slab.Rows)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(frames - f, slab.Frames), rows = Math.Min(height - y, slab.Rows);
            int above = y == 0 ? 0 : 1, below = y + rows == height ? 0 : 1;
            var raw = input.narrow(2, f, count).narrow(3, y - above, rows + above + below);
            var expanded = nn.functional.interpolate(Frames(raw), [raw.size(3) * 2, width]);
            var value = Volume(nn.functional.conv2d(expanded, kernel, bias, padding: [1, 1]), count);
            if (whole) return value.MoveToOuterDisposeScope().MoveToOuterDisposeScope();
            output!.narrow(2, f, count).narrow(3, 2 * y, 2 * rows).copy_(value.narrow(3, 2 * above, 2 * rows));
        }
        return output!.MoveToOuterDisposeScope();
    }
}
