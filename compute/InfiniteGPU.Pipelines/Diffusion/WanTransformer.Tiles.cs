using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanTransformer
{
    // At most two timestep rows exist: the fixed reference frame and the generated
    // frames. Broadcast them directly into the active rows without expanding six grids.
    private static void Scale(Tensor values, Tensor factor, Tensor? bias, int frame, long start = 0)
    {
        long count = values.size(1);
        long first = factor.size(1) == 1 ? count : Math.Clamp(frame - start, 0, count);
        if (first > 0) Apply(0, first, 0);
        if (first < count) Apply(first, count - first, 1);

        void Apply(long index, long length, int row)
        {
            var target = values.narrow(1, index, length);
            target.mul_(factor.narrow(1, row, 1));
            if (bias is not null) target.add_(bias.narrow(1, row, 1));
        }
    }

    private Tensor Modulate(Tensor x, Tensor shift, Tensor scale, int frame, long start = 0)
    {
        var normalized = nn.functional.layer_norm(x, [x.size(-1)], eps: config.Eps);
        Scale(normalized, 1 + scale, shift, frame, start);
        return normalized;
    }

    private Tensor Fuse(Tensor state, Tensor projected, Tensor text, Tensor cosine, Tensor sine, string layer, int frame,
        int pairedColumns, int history)
    {
        using var scope = NewDisposeScope();
        var gates = (projected + weights[layer + "scale_shift_table"]).unbind(2);
        Tensor fused;
        using (var context = NewDisposeScope())
        {
            var normalized = Modulate(state, gates[0], gates[1], frame);
            var contextual = Attention(normalized, layer + "attn1", cosine, sine, history: history);
            Scale(contextual, gates[2], null, frame);
            contextual.add_(state);
            var cross = weights.Has(layer + "norm2.weight") ? weights.Norm(contextual, layer + "norm2", config.Eps) : contextual;
            if (pairedColumns > 0) cross = Split(cross, pairedColumns);
            var delta = Attention(cross, layer + "attn2", cosine, sine, text);
            if (pairedColumns > 0) delta = Combine(delta.narrow(0, 0, 1), delta.narrow(0, 1, 1), pairedColumns);
            fused = contextual.add_(delta).MoveToOuterDisposeScope();
        }

        for (long start = 0; start < fused.size(1); start += tile)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            var chunk = fused.narrow(1, start, Math.Min(tile, fused.size(1) - start));
            var input = Modulate(chunk, gates[3], gates[4], frame, start);
            var feed = weights.Linear(input, layer + "ffn.net.0.proj");
            var branch = weights.Linear(Neural.Activate(feed, "gelu_new"), layer + "ffn.net.2");
            Scale(branch, gates[5], null, frame, start);
            chunk.add_(branch);
        }
        return fused.MoveToOuterDisposeScope();
    }
}
