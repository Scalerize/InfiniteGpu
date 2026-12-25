using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Bidirectional attention between latent and conditioning rows. Each query sees the
/// complete sequence, including the final timestep rows, even when heads are processed in groups.</summary>
internal sealed class FlowTransformer(StageContext stage, FlowConfiguration config, string prefix)
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly int _tile = stage.Limits.PrefillChunkTokens;

    internal void Apply(Tensor state, int begin, int end, bool sequential = false)
    {
        using var scope = NewDisposeScope();
        int length = checked((int)state.size(1));
        var layout = config.AttentionLayout(_tile);
        bool grouped = layout.HeadsPerGroup > 0;
        var query = grouped || config.QueryByTile(_tile) ? null : empty_like(state);
        int heads = query is null ? 0 : HeadMajorAttention.BatchHeads(config.NumHeads, length, layout.AttentionRows);
        var key = grouped ? null : heads == 0 ? empty_like(state) :
            empty([1, config.NumHeads, length, config.HiddenSize / config.NumHeads], state.dtype, device: state.device);
        var value = key is null ? null : empty_like(key);
        bool separate = sequential || end - begin > 1 && stage.End - stage.Start == end - begin;
        for (int layer = begin; layer < end; layer++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            string root = $"{prefix}shared_blocks.{layer}.";
            int rows = layer == config.NumSharedBlocks - 1 ? config.Patches : length;
            using var component = separate ? _weights.Component(root[..^1], sequential: true) : null;
            var context = component == null ? stage : stage with { Weights = component };
            var current = component == null ? this : new FlowTransformer(context, config, "");
            if (component != null) root = "";
            if (grouped) new FlowAttentionGroups(context, config, layout).Apply(state, root, rows);
            else
            {
                current.Project(state, query, key!, value!, root, length, layout.ProjectionRows);
                current.Attend(state, query, key!, value!, root, rows, layout.AttentionRows, heads);
            }
            current.FeedForward(state, root, rows, layout.ProjectionRows);
        }
    }

    internal static Tensor Normalize(Tensor x, Tensor scale, double epsilon = 1e-6)
    {
        using var scope = NewDisposeScope();
        var inverse = x.square().mean([-1], keepdim: true).add_(epsilon).rsqrt_();
        return x.mul(inverse).mul_(scale).MoveToOuterDisposeScope();
    }

    internal void Project(Tensor state, Tensor? query, Tensor key, Tensor value, string root, int length, int step)
    {
        var norm = _weights[root + "norm1.scale"];
        var queryNorm = _weights[root + "attn.rmsnorm_q.scale"];
        var keyNorm = _weights[root + "attn.rmsnorm_k.scale"];
        string matrix = root + "attn.linear_qkv";
        for (int i = 0; i < length;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(length - i, step);
            var input = Normalize(state.narrow(1, i, rows), norm);
            var parts = query is null
                ? _weights.ProjectRows(input, matrix, config.HiddenSize, checked(2 * config.HiddenSize)).chunk(2, -1)
                : _weights.Linear(input, matrix).chunk(3, -1);
            // Normalize across the complete projected width before splitting into heads.
            if (query is not null) query.narrow(1, i, rows).copy_(Normalize(parts[0], queryNorm, 1e-8));
            Store(key, Normalize(parts[^2], keyNorm, 1e-8), i, rows);
            Store(value, parts[^1], i, rows);
            i += rows;
        }

        void Store(Tensor target, Tensor source, int first, int rows)
        {
            if (target.ndim == 3) target.narrow(1, first, rows).copy_(source);
            else target.narrow(2, first, rows).copy_(HeadMajorAttention.Split(source, config.NumHeads));
        }
    }

    private Tensor Query(Tensor rows, string root)
    {
        using var scope = NewDisposeScope();
        var input = Normalize(rows, _weights[root + "norm1.scale"]);
        var raw = _weights.ProjectRows(input, root + "attn.linear_qkv", 0, config.HiddenSize);
        return Normalize(raw, _weights[root + "attn.rmsnorm_q.scale"], 1e-8).MoveToOuterDisposeScope();
    }

    internal void Attend(Tensor state, Tensor? query, Tensor key, Tensor value, string root, int length, int step, int heads = 0)
    {
        if (heads != 0) HeadMajorAttention.Apply(query!, key, value, length, step, heads, stage.Cancellation);
        var scale = _weights[root + "attn_scale"];
        string matrix = root + "attn.linear_out";
        // Even a non-fused SDPA implementation can materialize at most one sequence's worth
        // of scores per query tile when the tile fits in the width of one head.
        for (int i = 0; i < length;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(length - i, step);
            // Keys and values were captured from the unchanged state. Each query owns exactly
            // its output rows, so in-place updates cannot affect any subsequent query.
            var residual = state.narrow(1, i, rows);
            var q = query?.narrow(1, i, rows) ?? Query(residual, root);
            var attended = heads == 0 ? Neural.Attention(q, key, value, config.NumHeads) : q;
            var update = _weights.Linear(attended, matrix);
            residual.add_(update.mul_(scale));
            i += rows;
        }
    }

    internal void FeedForward(Tensor state, string root, int length, int step)
    {
        var norm = _weights[root + "norm2.scale"];
        var scale = _weights[root + "mlp_scale"];
        string gate = root + "mlp.w1", activation = root + "mlp.w3", output = root + "mlp.w2";
        var first = _weights.Describe(gate + ".weight");
        var second = _weights.Describe(activation + ".weight");
        // Preserve zero-copy mapping for interleaved projection weights. For widened or adjacent
        // matrices the shared policy can choose a single GEMM without duplicating mapped copies.
        bool canPack = first.DType != "F32" && second.DType != "F32" ||
            first.File == second.File && second.Offset == first.Offset + first.Length;
        for (int i = 0; i < length;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(length - i, step);
            var residual = state.narrow(1, i, rows);
            var input = Normalize(residual, norm);
            var (left, right) = canPack ? _weights.Pair(input, gate, activation) :
                (_weights.Linear(input, gate), _weights.Linear(input, activation));
            var hidden = nn.functional.silu(left).mul_(right);
            var update = _weights.Linear(hidden, output);
            residual.add_(update.mul_(scale));
            i += rows;
        }
    }
}
