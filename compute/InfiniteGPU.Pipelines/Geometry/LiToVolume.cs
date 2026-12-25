using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Decode a sparse-structure latent into cell centres. Internal activations stay in
/// Z,Y,X,C order so channel normalization and sub-voxel shuffle need no channel-first copies.</summary>
internal sealed class LiToVolume(ModelWeights weights, LiToConfiguration config, int prefillChunkTokens,
    CancellationToken cancellation, string root = LiToConfiguration.Volume)
{
    internal Tensor Transform(Tensor input, int index)
    {
        using var scope = NewDisposeScope();
        var grid = config.Grid(index);
        var name = config.VolumePrefix(index, root);
        var x = index == 0 ? Convolve(input, root + "input_layer") : input;
        if (grid.Upsample) return Convolve(x, name + ".conv", upsample: grid).MoveToOuterDisposeScope();
        var hidden = Convolve(x, name + ".conv1", name + ".norm1");
        // The second convolution reads only the completed first projection. Its residual can
        // be accumulated into the consumed input without holding another full volume.
        var residual = Convolve(hidden, name + ".conv2", name + ".norm2", x);
        hidden.Dispose();
        if (index + 1 < config.VolumeBlocks) return residual.MoveToOuterDisposeScope();

        var logits = Convolve(residual, root + "out_layer.2", root + "out_layer.0");
        if (!isfinite(logits).all().item<bool>()) throw new InvalidDataException("Invalid occupancy logits.");
        // A logit of zero is a probability of 0.5. Sparse output uses X,Y,Z order.
        var occupied = logits.squeeze(-1).permute(2, 1, 0).flatten().ge(0).nonzero().flatten().to_type(ScalarType.Int32);
        if (occupied.numel() == 0) occupied = tensor(new[] { -1 }); // Empty frame sentinel.
        return occupied.MoveToOuterDisposeScope();
    }

    private Tensor Convolve(Tensor input, string name, string? normalization = null,
        Tensor? residual = null, LiToGrid? upsample = null)
    {
        var kernel = weights[name + ".weight"];
        var bias = weights[name + ".bias"];
        int side = checked((int)input.size(0));
        int step = config.SlabDepth(side, prefillChunkTokens);
        int size = upsample?.OutputSize ?? side;
        long channels = upsample?.OutputChannels ?? kernel.size(0);
        var output = residual?.alias() ?? empty([size, size, size, channels], ScalarType.Float32);
        for (int first = 0; first < side; first += step)
        {
            cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            int count = Math.Min(step, side - first);
            int before = first == 0 ? 0 : 1;
            int after = first + count == side ? 0 : 1;
            var source = input.narrow(0, first - before, count + before + after);
            // Layer normalization is independent per cell. Normalize the physical halo before
            // padding, otherwise the learned bias at a padded cell changes the boundary values.
            if (normalization is not null) source = F.silu(weights.Norm(source, normalization, 1e-5), inplace: true);
            // Read exactly the dependency halo. Only physical volume boundaries are padded.
            if (before + after != 2)
                source = F.pad(source, new long[] { 0, 0, 0, 0, 0, 0, 1 - before, 1 - after });
            var slab = F.conv3d(source.permute(3, 0, 1, 2).unsqueeze(0), kernel, bias, padding: [0, 1, 1]);
            var channelsLast = slab.squeeze(0).permute(1, 2, 3, 0);
            if (upsample.HasValue)
            {
                // Scatter each channel group directly into its 2x2x2 output neighbourhood.
                // Both views share their storage with an existing tensor.
                var voxels = channelsLast.view(count, side, side, channels, 2, 2, 2).permute(0, 4, 1, 5, 2, 6, 3);
                output.narrow(0, 2 * first, 2 * count).view(count, 2, side, 2, side, 2, channels).copy_(voxels);
                continue;
            }
            var destination = output.narrow(0, first, count);
            if (residual is null) destination.copy_(channelsLast);
            else destination.add_(channelsLast);
        }
        return output;
    }
}
