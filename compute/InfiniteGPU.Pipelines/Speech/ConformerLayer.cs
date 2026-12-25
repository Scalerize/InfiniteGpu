using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class ConformerLayer(StageContext stage, Tensor input, int hidden, int heads, string activation,
    string prefix = "", WaveformConformer? layout = null, double epsilon = 1e-5)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly ConformerAttention _attention = new(stage, input, hidden, heads, layout);
    private readonly double _epsilon = layout is { Channels: > 0 } ? epsilon : 1e-5;

    internal Tensor Transform(Tensor state, int index)
    {
        using var scope = NewDisposeScope();
        string path = prefix + $"encoder.layers.{index}.";
        var x = FeedForward(state, path, 1);
        using (var block = NewDisposeScope())
        {
            var normalized = Norm(x, path + (layout == null ? "norm_self_att" : "self_attn_layer_norm"));
            x.add_(_attention.Transform(normalized, path + "self_attn."));
        }
        using (var block = NewDisposeScope())
        {
            var normalized = Norm(x, path + (layout == null ? "norm_conv" : "conv_module.layer_norm"));
            x.add_(Convolve(normalized, path + (layout == null ? "conv." : "conv_module.")));
        }
        x = FeedForward(x, path, 2);
        return Norm(x, path + (layout == null ? "norm_out" : "final_layer_norm")).MoveToOuterDisposeScope();
    }

    private Tensor Norm(Tensor state, string path) => _weights.Norm(state, path, _epsilon);

    private Tensor FeedForward(Tensor state, string path, int index)
    {
        using var scope = NewDisposeScope();
        string name = path + (layout == null ? "feed_forward" : "ffn") + index;
        var x = Norm(state, layout == null ? path + "norm_feed_forward" + index : name + "_layer_norm");
        var inner = Neural.Activate(_weights.Linear(x, name + (layout == null ? ".linear1" : ".intermediate_dense")), activation);
        var output = _weights.Linear(inner, name + (layout == null ? ".linear2" : ".output_dense"));
        return output.mul_(.5).add_(state).MoveToOuterDisposeScope();
    }

    private Tensor Convolve(Tensor x, string path)
    {
        using var scope = NewDisposeScope();
        Tensor Pointwise(Tensor source, int index)
        {
            string key = path + "pointwise_conv" + index;
            return _weights.Linear(source, _weights[key + ".weight"].squeeze(-1), _weights.Optional(key + ".bias"));
        }

        bool causal = layout?.Causal == true;
        var gated = Pointwise(x, 1).glu(-1).transpose(1, 2);
        var kernel = _weights[path + "depthwise_conv.weight"];
        if (causal) gated = nn.functional.pad(gated, new long[] { kernel.size(2) - 1, 0 });
        var y = nn.functional.conv1d(gated, kernel, _weights.Optional(path + "depthwise_conv.bias"),
            padding: causal ? 0 : kernel.size(2) / 2, groups: hidden);
        Tensor normalized;
        if (causal) normalized = Norm(y.transpose(1, 2), path + "depthwise_layer_norm");
        else
        {
            string norm = path + (layout == null ? "norm." : "batch_norm.");
            normalized = nn.functional.batch_norm(y, _weights[norm + "running_mean"], _weights[norm + "running_var"],
                _weights[norm + "weight"], _weights[norm + "bias"], training: false).transpose(1, 2);
        }
        return Pointwise(Neural.Activate(normalized, activation), 2).MoveToOuterDisposeScope();
    }
}
