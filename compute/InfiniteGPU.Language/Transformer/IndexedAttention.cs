using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Gate exact attention by a learned index over mean-pooled keys. The index
/// is unnecessary whenever all complete groups are visible to every query.</summary>
internal sealed class IndexedAttention(IGatedWeights weights, string prefix, GroupedKeyIndex index, double epsilon)
{
    internal Tensor? Attend(Tensor input, Tensor q, Tensor k, Tensor v, RotaryTable rotation, TransformerShape model,
        LayerCache? cache, int position, int count, CancellationToken ct)
    {
        int columns = checked(position + count);
        int context = cache?.Context ?? columns;
        if (!index.RequiresSelection(context)) return null;

        using var scope = NewDisposeScope();
        var rows = Select(input, rotation, cache?.IndexHistory, context, position, count, ct);
        if (rows == null) return null;
        if (cache?.Pages is { } pages)
            return pages.Attend(q, k, v, model, position, count, ct,
                selection: rows).MoveToOuterDisposeScope();
        if (cache != null) (k, v) = cache.Append(k, v, position, count);

        // A training graph must retain the original K/V buffers. A dense mask allows
        // autodiff to aggregate gradients without saving copies for individual queries.
        if (cache == null || count > 1 && columns <= 2L * index.Budget &&
            (long)columns * count * sizeof(float) <= PipelinePlanner.MaximumPrefixMaskBytes)
        {
            int group = model.Heads / model.KeyValueHeads;
            var queries = q.reshape(model.KeyValueHeads, group, count, model.HeadWidth);
            var mask = rows.Mask(0, columns, q.device).to_type(q.dtype);
            var attended = F.scaled_dot_product_attention(queries, k.unsqueeze(1), v.unsqueeze(1), mask);
            return attended.reshape(model.Heads, count, model.HeadWidth).transpose(0, 1)
                .reshape(count, model.QueryWidth).MoveToOuterDisposeScope();
        }

        return Gather(rows, q, k, v, model, count, ct).MoveToOuterDisposeScope();
    }

    private KeySelection? Select(Tensor input, RotaryTable rotation, KeyIndexHistory? history, int context,
        int position, int count, CancellationToken ct)
    {
        // The indices are discrete. Never retain a graph for the rank calculation.
        using var detached = no_grad();
        using var scope = NewDisposeScope();
        int dim = index.Channels, group = index.GroupSize;
        var packed = weights.Project(input, prefix + "index_qk_proj", ct);
        var key = packed.narrow(1, (long)index.Heads * dim, dim);
        var combined = cat([key, rotation.Cos.squeeze(0), rotation.Sin.squeeze(0)], 1);
        if (history?.Tail is { } tail) combined = cat([tail, combined], 0);
        int total = checked(position + count);
        int complete = total / group - position / group;
        int remaining = total % group;
        if (combined.size(0) != (long)complete * group + remaining)
            throw new InvalidDataException("Discontinuous compressed attention history.");
        history?.KeepTail(remaining == 0 ? null : combined.narrow(0, (long)complete * group, remaining));
        int half = checked((int)rotation.Cos.size(-1));
        Tensor compressed;
        if (complete != 0)
        {
            var groups = combined.narrow(0, 0, (long)complete * group).view(complete, group, -1);
            var pooled = groups.narrow(2, 0, dim).to_type(ScalarType.Float32).mean([1]).to_type(input.dtype);
            var normalized = DecoderBlock.Normalize(pooled, weights[prefix + "k_layernorm.weight"], epsilon);
            var first = groups.select(1, 0);
            compressed = RotaryTable.Rotate(normalized, first.narrow(1, dim, half), first.narrow(1, dim + half, half));
        }
        else
        {
            if (total < group) return null;
            compressed = empty(0, dim, input.dtype, input.device);
        }
        if (history != null) compressed = history.Append(compressed, position / group, context / group);
        if (!index.RequiresSelection(total)) return null;
        var raw = packed.narrow(1, 0, (long)index.Heads * dim).view(count, index.Heads, dim);
        var query = DecoderBlock.Normalize(raw, weights[prefix + "q_layernorm.weight"], epsilon);
        var queries = rotation.Rotate(query.transpose(0, 1)).transpose(0, 1);
        return KeySelection.Rank(queries, compressed, position, index, ct);
    }

    internal static Tensor Gather(KeySelection selected, Tensor q, Tensor k, Tensor v, TransformerShape model,
        int count, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int kv = model.KeyValueHeads;
        var output = empty(count, model.QueryWidth, q.dtype, q.device);
        var rows = empty(selected.MaximumKeys, ScalarType.Int64, CPU);
        var destination = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(rows.bytes);
        for (int i = 0; i < count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var row = NewDisposeScope();
            int length = selected.CopyIndices(i, destination);
            var ids = rows.narrow(0, 0, length).to(q.device);
            var query = q.select(1, i).reshape(1, kv, model.Heads / kv, model.HeadWidth);
            var result = F.scaled_dot_product_attention(query, k.index_select(1, ids).unsqueeze(0),
                v.index_select(1, ids).unsqueeze(0));
            output.select(0, i).copy_(result.flatten());
        }
        return output.MoveToOuterDisposeScope();
    }
}
