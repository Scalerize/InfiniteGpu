using InfiniteGPU.Compute.Planning;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal static class VideoConvolution
{
    internal static Tensor Causal(Tensor input, Tensor kernel, Tensor? bias, int tile, CancellationToken ct,
        Func<Tensor, Tensor>? transform = null, bool replicate = false)
    {
        var padding = replicate ? PaddingModes.Replicate : PaddingModes.Constant;
        return Temporal(input, kernel, bias, tile, ct, true, padding, padding, transform);
    }

    // Clip only at actual volume boundaries. Both predecessors and successors
    // remain visible across slab boundaries in a bidirectional decoder.
    internal static Tensor Temporal(Tensor input, Tensor kernel, Tensor? bias, int tile, CancellationToken ct,
        bool causal, PaddingModes temporalPadding, PaddingModes spatialPadding, Func<Tensor, Tensor>? transform = null)
    {
        using var scope = NewDisposeScope();
        if (input.shape is not [1, _, _, _, _] || kernel.shape is not [_, _, _, _, _] ||
            kernel.size(1) != input.size(1) || kernel.size(3) % 2 == 0 || kernel.size(4) % 2 == 0)
            throw new InvalidDataException("Incompatible video kernel.");
        int frames = checked((int)input.size(2)), height = checked((int)input.size(3));
        var slab = VolumeSlab.Select(frames, height, tile);
        bool whole = slab.Frames == frames && slab.Rows == height;
        var output = whole ? null : empty([1, kernel.size(0), frames, height, input.size(4)], input.dtype);
        long future = causal ? 0 : kernel.size(2) / 2;
        long past = kernel.size(2) - 1 - future, radius = kernel.size(3) / 2;
        bool zero = spatialPadding == PaddingModes.Constant;
        long padHeight = zero && slab.Rows == height ? radius : 0;
        long width = kernel.size(4) / 2, padWidth = zero ? width : 0;
        for (long f = 0; f < frames; f += slab.Frames)
        for (long y = 0; y < height; y += slab.Rows)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long count = Math.Min(frames - f, slab.Frames), rows = Math.Min(height - y, slab.Rows);
            long prior = Math.Min(f, past), after = Math.Min(frames - f - count, future);
            long above = Math.Min(y, radius), below = Math.Min(height - y - rows, radius);
            var source = input.narrow(2, f - prior, count + prior + after).narrow(3, y - above, rows + above + below);
            if (transform != null) source = transform(source);
            long top = radius - padHeight - above, bottom = radius - padHeight - below;
            long before = past - prior, end = future - after, side = width - padWidth;
            if (before + end > 0 && temporalPadding != spatialPadding)
            {
                source = nn.functional.pad(source, new long[] { 0, 0, 0, 0, before, end }, temporalPadding);
                before = end = 0;
            }
            if (top + bottom + side + before + end > 0)
                source = nn.functional.pad(source, new long[] { side, side, top, bottom, before, end }, spatialPadding);
            var value = nn.functional.conv3d(source, kernel, bias, padding: [0, padHeight, padWidth]);
            if (whole) return value.MoveToOuterDisposeScope().MoveToOuterDisposeScope();
            output!.narrow(2, f, count).narrow(3, y, rows).copy_(value);
        }
        return output!.MoveToOuterDisposeScope();
    }

    internal static Tensor Resize(Tensor x, long frames, long height, long width)
    {
        using var scope = NewDisposeScope();
        if (frames % 2 == 0 || frames == 1 || frames == x.size(2))
            return nn.functional.interpolate(x, [frames, height, width]).MoveToOuterDisposeScope();
        var first = nn.functional.interpolate(x.narrow(2, 0, 1), [1, height, width]);
        var rest = nn.functional.interpolate(x.narrow(2, 1, x.size(2) - 1).contiguous(), [frames - 1, height, width]);
        return cat([first, rest], 2).MoveToOuterDisposeScope();
    }
}
