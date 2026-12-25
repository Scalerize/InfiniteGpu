using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal static class GatedPositionBias
{
    internal static Tensor Distances(ModelWeights weights, WaveformGeometry geometry, int frames) =>
        RelativePositions.Distances(weights, geometry.Prefix + WaveformGeometry.PositionTable,
            frames, geometry.Buckets, geometry.MaxDistance, bidirectional: true);

    internal static Func<long, long, Tensor> ForLayer(ModelWeights weights, string path, Tensor input, Tensor distances)
    {
        long frames = input.size(1), heads = distances.size(0);
        var perHead = input.view(1, frames, heads, -1);
        var logits = weights.Linear(perHead, path + "gru_rel_pos_linear");
        var gates = logits.view(1, frames, heads, 2, 4).sum(-1).transpose(1, 2).sigmoid_();
        var strength = gates.narrow(-1, 0, 1) * (gates.narrow(-1, 1, 1) * weights[path + "gru_rel_pos_const"] - 1) + 2;
        return (first, rows) =>
        {
            var bias = RelativePositions.Rows(distances, first, rows);
            return bias.mul_(strength.narrow(2, first, rows));
        };
    }
}
