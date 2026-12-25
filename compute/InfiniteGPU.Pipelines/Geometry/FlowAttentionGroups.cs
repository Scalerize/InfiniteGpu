using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Process independent heads without holding the complete keys and values in RAM.
/// The first group also computes the full-width RMS factors for every token. Later groups
/// reuse those scalars and project just the required channels from the unchanged residual.</summary>
internal sealed class FlowAttentionGroups(StageContext stage, FlowConfiguration config, FlowAttentionLayout layout)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly int _headWidth = config.HiddenSize / config.NumHeads;

    internal void Apply(Tensor state, string root, int length)
    {
        using var scope = NewDisposeScope();
        int width = layout.HeadsPerGroup * _headWidth;
        var q = empty([1, config.Tokens, width], ScalarType.Float32);
        var k = empty_like(q);
        var v = empty_like(q);
        var qFactor = empty([1, config.Tokens, 1], ScalarType.Float32);
        var kFactor = empty_like(qFactor);
        var attended = empty([1, length, config.HiddenSize], ScalarType.Float32);
        for (int first = 0; first < config.HiddenSize; first += width)
        {
            using var group = NewDisposeScope();
            int columns = Math.Min(width, config.HiddenSize - first);
            var query = q.narrow(2, 0, columns);
            var key = k.narrow(2, 0, columns);
            var value = v.narrow(2, 0, columns);
            Project(state, root, first, query, key, value, qFactor, kFactor);
            for (int i = 0; i < length;)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var tile = NewDisposeScope();
                int rows = Math.Min(layout.AttentionRows, length - i);
                var result = Neural.Attention(query.narrow(1, i, rows), key, value, columns / _headWidth);
                attended.narrow(1, i, rows).narrow(2, first, columns).copy_(result);
                i += rows;
            }
        }

        var scale = _weights[root + "attn_scale"];
        string output = root + "attn.linear_out";
        for (int i = 0; i < length;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(layout.ProjectionRows, length - i);
            var update = _weights.Linear(attended.narrow(1, i, rows), output);
            state.narrow(1, i, rows).add_(update.mul_(scale));
            i += rows;
        }
    }

    private void Project(Tensor state, string root, int first, Tensor query, Tensor key, Tensor value,
        Tensor qFactor, Tensor kFactor)
    {
        int width = config.HiddenSize;
        int columns = checked((int)query.size(2));
        var norm = _weights[root + "norm1.scale"];
        var qScale = _weights[root + "attn.rmsnorm_q.scale"].narrow(-1, first, columns);
        var kScale = _weights[root + "attn.rmsnorm_k.scale"].narrow(-1, first, columns);
        string projection = root + "attn.linear_qkv";
        for (int i = 0; i < config.Tokens;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(layout.ProjectionRows, config.Tokens - i);
            var x = FlowTransformer.Normalize(state.narrow(1, i, rows), norm);
            var qNorm = qFactor.narrow(1, i, rows);
            var kNorm = kFactor.narrow(1, i, rows);
            Tensor q, k;
            if (first == 0)
            {
                var pair = _weights.ProjectRows(x, projection, 0, 2 * width).chunk(2, -1);
                qNorm.copy_(Inverse(pair[0]));
                kNorm.copy_(Inverse(pair[1]));
                q = pair[0].narrow(2, 0, columns);
                k = pair[1].narrow(2, 0, columns);
            }
            else
            {
                q = _weights.ProjectRows(x, projection, first, columns);
                k = _weights.ProjectRows(x, projection, width + first, columns);
            }
            query.narrow(1, i, rows).copy_(q.mul_(qNorm).mul_(qScale));
            key.narrow(1, i, rows).copy_(k.mul_(kNorm).mul_(kScale));
            value.narrow(1, i, rows).copy_(_weights.ProjectRows(x, projection, 2 * width + first, columns));
            i += rows;
        }
    }

    private static Tensor Inverse(Tensor x) => x.square().mean([-1], keepdim: true).add_(1e-8).rsqrt_();
}
