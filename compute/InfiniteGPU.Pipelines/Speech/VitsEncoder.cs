using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed partial class VitsModel
{
    private Tensor Encode(Tensor x, int layer)
    {
        using var scope = NewDisposeScope();
        var prefix = $"text_encoder.encoder.layers.{layer}";
        string attention = prefix + ".attention";
        long length = x.size(1);
        int heads = config.NumAttentionHeads;
        int width = config.HiddenSize / heads;
        Tensor Project(string projection) => _weights.Linear(x, attention + projection)
            .view(length, heads, width).transpose(0, 1);
        var q = Project(".q_proj").mul_(1 / Math.Sqrt(width));
        var k = Project(".k_proj");
        var v = Project(".v_proj");
        var scores = q.bmm(k.transpose(1, 2));
        if (_weights.Optional(attention + ".emb_rel_k") is { } relativeKey)
        {
            // Only 2w+1 diagonals have nonzero relative keys. Avoid a (2T-1) padded projection.
            var offsets = q.matmul(relativeKey.transpose(1, 2));
            long w = relativeKey.size(1) / 2;
            for (long d = Math.Max(1 - length, -w); d <= Math.Min(length - 1, w); d++)
                scores.diagonal(d, 1, 2).add_(offsets.select(2, d + w).narrow(1, Math.Max(-d, 0), length - Math.Abs(d)));
        }
        var probabilities = scores.softmax(-1);
        var values = probabilities.bmm(v);
        if (_weights.Optional(attention + ".emb_rel_v") is { } relativeValue)
        {
            long w = relativeValue.size(1) / 2;
            var band = zeros(heads, length, 2 * w + 1);
            for (long d = Math.Max(1 - length, -w); d <= Math.Min(length - 1, w); d++)
                band.select(2, d + w).narrow(1, Math.Max(-d, 0), length - Math.Abs(d))
                    .copy_(probabilities.diagonal(d, 1, 2));
            values.add_(band.matmul(relativeValue));
        }
        var outputs = _weights.Linear(values.transpose(0, 1).reshape(1, length, -1), attention + ".out_proj");
        var residual = _weights.Norm(x + outputs, prefix + ".layer_norm", config.LayerNormEps);
        var hidden = Conv(residual.transpose(1, 2), prefix + ".feed_forward.conv_1");
        hidden = config.HiddenAct switch
        {
            "relu" => hidden.relu_(),
            "gelu" => hidden.gelu(),
            "silu" => nn.functional.silu(hidden),
            _ => throw new NotSupportedException("Unsupported VITS activation.")
        };
        var y = Conv(hidden, prefix + ".feed_forward.conv_2").transpose(1, 2);
        return _weights.Norm(residual + y, prefix + ".final_layer_norm", config.LayerNormEps).MoveToOuterDisposeScope();
    }
}
