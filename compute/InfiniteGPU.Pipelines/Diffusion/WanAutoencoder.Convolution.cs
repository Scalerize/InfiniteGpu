using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanAutoencoder
{
    private Tensor Conv(Tensor input, string name, string? norm = null) =>
        weights.Filters(name, input.numel() / input.size(1),
            (kernel, bias) => Convolve(input, kernel, bias, norm));

    private Tensor Convolve(Tensor input, Tensor kernel, Tensor? bias, string? norm)
    {
        using var scope = NewDisposeScope();
        if (input.shape is not [1, _, _, _, _] || kernel.shape is not [_, _, _, _, _] ||
            kernel.size(1) != input.size(1) || kernel.size(3) % 2 == 0 || kernel.size(4) % 2 == 0)
            throw new InvalidDataException("Incompatible causal video kernel.");
        int frames = checked((int)input.size(2)), height = checked((int)input.size(3));
        var slab = VolumeSlab.Select(frames, height, tile);
        bool whole = slab.Frames == frames && slab.Rows == height;
        var output = whole ? null : empty([1, kernel.size(0), frames, height, input.size(4)], input.dtype);
        long temporal = kernel.size(2) - 1, radius = kernel.size(3) / 2;
        long padHeight = slab.Rows == height ? radius : 0;
        for (long f = 0; f < frames; f += slab.Frames)
        for (long y = 0; y < height; y += slab.Rows)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(frames - f, slab.Frames), rows = Math.Min(height - y, slab.Rows);
            long prior = Math.Min(f, temporal);
            long above = Math.Min(y, radius), below = Math.Min(height - y - rows, radius);
            var source = input.narrow(2, f - prior, count + prior).narrow(3, y - above, rows + above + below);
            if (norm != null) source = Norm(source, norm).silu_();
            long top = radius - padHeight - above, bottom = radius - padHeight - below;
            if (top + bottom + temporal - prior > 0)
                source = nn.functional.pad(source, new long[] { 0, 0, top, bottom, temporal - prior, 0 });
            var value = nn.functional.conv3d(source, kernel, bias, padding: [0, padHeight, kernel.size(4) / 2]);
            if (whole) return value.MoveToOuterDisposeScope().MoveToOuterDisposeScope();
            output!.narrow(2, f, count).narrow(3, y, rows).copy_(value);
        }
        return output!.MoveToOuterDisposeScope();
    }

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
