using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class DiffusionBlocks
{
    internal Tensor TemporalResidual(Tensor spatial, string root)
    {
        using var scope = NewDisposeScope();
        var original = Volume(spatial);
        var hidden = original;
        for (int layer = 1; layer <= 4; layer++)
        {
            ct.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            string path = $"{root}.conv{layer}.";
            var x = nn.functional.silu(Group(hidden, path + "0", 1e-5));
            var next = TemporalConv(x, path + (layer == 1 ? "2" : "3"));
            if (layer > 1) hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();
        }
        return Images(hidden.add_(original)).MoveToOuterDisposeScope();
    }

    /// <summary>One independent sequence per spatial location. Slice the outer batch only,
    /// keeping all frames of a site together for attention and normalization.</summary>
    internal Tensor TemporalAttention(Tensor spatial, Tensor? previous, string root, string condition, int heads)
    {
        using var scope = NewDisposeScope();
        long h = spatial.size(2), w = spatial.size(3);
        if (previous is not null && h > 1)
            spatial = ConditionSequence(spatial, previous, condition, heads);
        var volume = Group(Volume(spatial), root + ".norm", 1e-6);
        var sequence = Sequences(volume);
        var result = empty_like(sequence);
        long projection = weights.Describe(root + ".proj_in.weight").Dimensions[0];
        for (long start = 0; start < sequence.size(0);)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            long count = TemporalUnetLayout.Sites(sequence.size(0) - start, frames, projection, heads);
            var x = weights.Linear(sequence.narrow(0, start, count), root + ".proj_in");
            x = Transformer(x, null, root + ".transformer_blocks.0", heads);
            result.narrow(0, start, count).copy_(weights.Linear(x, root + ".proj_out"));
            start += count;
        }
        return (spatial + Frames(result, h, w)).MoveToOuterDisposeScope();
    }

    private Tensor ConditionSequence(Tensor spatial, Tensor previous, string root, int heads)
    {
        using var scope = NewDisposeScope();
        long h = spatial.size(2), w = spatial.size(3), n = previous.size(0);
        if (n < 1 || previous.ndim != 4 || !weights.Has(root + ".encoder_conv_in.weight"))
            throw new InvalidDataException("A previous clip requires a compatible temporal conditioning module.");
        // The time dimension does not change, so the spatial interpolation is bilinear per frame.
        var resized = nn.functional.interpolate(previous, [h, w], mode: InterpolationMode.Bilinear, align_corners: false);
        var encoded = weights.Convolve(resized.transpose(0, 1).unsqueeze(0), root + ".encoder_conv_in",
            [1, 1, 1], [0, 0, 0]);
        var context = Sequences(encoded);
        var query = Sequences(Volume(spatial));
        var result = empty_like(query);
        double center = (n + frames - 1) * .5;
        var positions = ((arange(n + frames, dtype: ScalarType.Float32) - center) / center * Math.PI)
            .cos().reshape(1, -1, 1);
        var reference = context + positions.narrow(1, 0, n);
        var offset = positions.narrow(1, n, frames);
        long patches = h * w;
        for (long start = 0; start < query.size(0);)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            long patch = start % patches;
            long count = TemporalUnetLayout.Sites(patches - patch, Math.Max(frames, n), context.size(-1), heads);
            var x = weights.Norm(query.narrow(0, start, count), root + ".hidden_ln", 1e-5);
            x = weights.Linear(x, root + ".hidden_proj_in").add_(offset);
            var prompt = reference.narrow(0, patch, count);
            for (int layer = 0; weights.Has($"{root}.transformer_blocks.{layer}.norm1.weight"); layer++)
            {
                using var step = NewDisposeScope();
                var next = Transformer(x, prompt, $"{root}.transformer_blocks.{layer}", heads, onlyCrossAttention: true);
                x.Dispose();
                x = next.MoveToOuterDisposeScope();
            }
            result.narrow(0, start, count).copy_(weights.Linear(x, root + ".hidden_proj_out"));
            start += count;
        }
        return (spatial + Frames(result, h, w)).MoveToOuterDisposeScope();
    }


    private static Tensor Sequences(Tensor volume) =>
        volume.permute(0, 3, 4, 2, 1).reshape(-1, volume.size(2), volume.size(1));

    private Tensor Frames(Tensor sequences, long height, long width) =>
        sequences.reshape(-1, height, width, frames, sequences.size(-1)).permute(0, 3, 4, 1, 2).flatten(0, 1);
}
