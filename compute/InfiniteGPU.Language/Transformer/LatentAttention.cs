using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Expand each new latent once. The shared positional key is rotated
/// before broadcasting to heads, independently of the unrotated content.</summary>
internal sealed class LatentAttention
{
    private readonly TransformerShape _model;
    private readonly LatentAttentionGeometry _shape;
    private readonly FrozenMatrix _query, _queryUp, _joint, _expand, _output;
    private readonly Tensor? _queryNorm, _queryBias, _jointBias, _outputBias;
    private readonly Tensor _jointNorm;
    private readonly AdaptiveMatrix? _matrix;
    private readonly IFrozenLinearDevice? _device;
    private readonly LatentIndexer? _index;

    internal LatentAttention(StageWeights weights, TransformerShape model, string key, int layer,
        AdaptiveMatrix? matrix, IFrozenLinearDevice? device)
    {
        (_model, _shape, _matrix, _device) = (model, model.Latent!, matrix, device);
        string query = _shape.QueryRank == 0 ? "q_proj." : "q_a_proj.";
        _query = weights.Projection(key + query + "weight");
        if (_shape.QueryRank > 0)
        {
            _queryNorm = weights[key + "q_a_layernorm.weight"];
            _queryUp = weights.Projection(key + "q_b_proj.weight");
        }
        _joint = weights.Projection(key + "kv_a_proj_with_mqa.weight");
        _jointNorm = weights[key + "kv_a_layernorm.weight"];
        _expand = weights.Projection(key + "kv_b_proj.weight");
        _output = weights.Projection(key + "o_proj.weight");
        if (model.AttentionBias)
        {
            _queryBias = weights[key + query + "bias"];
            _jointBias = weights[key + "kv_a_proj_with_mqa.bias"];
        }
        if (model.OutputBias) _outputBias = weights[key + "o_proj.bias"];
        if (_shape.Indexed(layer) && !weights.TensorFollower)
            _index = new(weights, key + "indexer.", _shape, matrix, device);
    }

    internal Tensor Forward(Tensor input, RotaryTable rotation, LayerCache cache, int position, int count,
        LatentState state, int layer, CancellationToken ct, int[]? received = null, bool wide = false)
    {
        using var scope = NewDisposeScope();
        int heads = _model.Heads, width = _model.HeadWidth;
        var query = _query.Project(input, _queryBias, ct, _matrix, _device);
        var reduced = query;
        if (_queryNorm is not null)
        {
            reduced = DecoderBlock.Normalize(query, _queryNorm, _model.Epsilon);
            query = _queryUp.Project(reduced, null, ct, _matrix, _device);
        }
        var q = query.view(count, heads, width).transpose(0, 1);
        q = cat([q.narrow(2, 0, _shape.Content),
            Rotate(q.narrow(2, _shape.Content, _shape.Rotary), rotation, _shape.Interleave)], 2);
        // YaRN's all-dimension scale belongs to the complete dot product.
        // RotaryTable has already applied the per-axis factor to both Q and K.
        if (_model.Scaling is { QueryScale: not 1 } scaling) q.mul_(scaling.QueryScale);
        var joint = _joint.Project(input, _jointBias, ct, _matrix, _device);
        var latent = DecoderBlock.Normalize(joint.narrow(1, 0, _shape.KeyValueRank), _jointNorm, _model.Epsilon);
        var positional = Rotate(joint.narrow(1, _shape.KeyValueRank, _shape.Rotary).unsqueeze(0),
            rotation, _shape.Interleave);
        var projections = _expand.Project(latent, null, ct, _matrix, _device)
            .view(count, heads, _shape.Content + _shape.Value).transpose(0, 1);
        var k = cat([projections.narrow(2, 0, _shape.Content), positional.expand(heads, -1, -1)], 2);
        var v = projections.narrow(2, _shape.Content, _shape.Value);
        // Use the ordinary page layout even when the value projection is narrower.
        if (_shape.Value < width) v = cat([v, zeros(heads, count, width - _shape.Value, input.dtype, input.device)], 2);
        if (state.Cycle == 0)
        {
            if (_index != null) state.Selection = _index.Select(input, reduced, rotation, cache, position, count, ct);
            else if (_shape.Indexed(layer)) state.Selection = KeySelection.Receive(position, count, _shape.Index!, received);
            else if (!_shape.Shared(layer)) state.Selection = null;
            state.Save(layer);
        }
        var selection = state.Selected(layer);
        var local = state.Window(layer);
        Tensor attended;
        if (local?.Pages is { } pages)
            attended = pages.Attend(q, k, v, _model, position, count, ct, selection: selection, prefix: cache.Pages);
        else if (local != null)
            attended = BothBanks(q, k, v, cache, local, selection, position, count, ct);
        else if (selection == null)
            attended = DecoderBlock.Grouped(q, k, v, rotation, _model, cache, position, count, ct);
        else if (cache.Pages != null)
            attended = cache.Pages.Attend(q, k, v, _model, position, count, ct, selection: selection);
        else
        {
            (k, v) = cache.Append(k, v, position, count);
            attended = IndexedAttention.Gather(selection, q, k, v, _model, count, ct);
        }
        if (_shape.Value != width)
            attended = attended.view(count, heads, width).narrow(2, 0, _shape.Value).reshape(count, -1);
        var result = wide ? _output.PartialSum(attended, _outputBias, ct)
            : _output.Project(attended, _outputBias, ct, _matrix, _device);
        return result.MoveToOuterDisposeScope();
    }

    internal static Tensor Rotate(Tensor x, RotaryTable rotation, bool interleave)
    {
        if (interleave)
            x = x.view(x.size(0), x.size(1), -1, 2).transpose(2, 3).reshape(x.shape);
        return rotation.Rotate(x);
    }

    private Tensor BothBanks(Tensor query, Tensor keys, Tensor values, LayerCache global, LayerCache local,
        KeySelection? selected, int position, int count, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int window = _shape.Loop!.Window;
        (keys, values) = local.Append(keys, values, position, count);
        int columns = position + count;
        var (prefixK, prefixV) = global.Stored(0, columns);
        var output = empty(count, _model.QueryWidth, query.dtype, query.device);
        var rows = selected == null ? null : empty(selected.MaximumKeys, ScalarType.Int64, CPU);
        // Only one query's selected rows are materialized. Both banks participate
        // in the same normalization, even when they cover the same timestamps.
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var row = NewDisposeScope();
            int visible = position + i + 1;
            Tensor key, value;
            if (selected == null)
            {
                key = prefixK.narrow(1, 0, visible);
                value = prefixV.narrow(1, 0, visible);
            }
            else
            {
                int n = selected.CopyIndices(i, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(rows!.bytes));
                var ids = rows.narrow(0, 0, n).to(query.device);
                key = prefixK.index_select(1, ids);
                value = prefixV.index_select(1, ids);
            }
            int length = Math.Min(window, visible);
            long start = keys.size(1) - count + i + 1 - length;
            // Join logits only. Concatenating expanded keys and values would copy
            // hundreds of MiB per token at large head counts and index budgets.
            var q = query.narrow(1, i, 1);
            var prefix = q.bmm(key.transpose(1, 2));
            var recent = q.bmm(keys.narrow(1, start, length).transpose(1, 2));
            var probs = cat([prefix, recent], 2).to_type(ScalarType.Float32)
                .mul_(1 / Math.Sqrt(_model.HeadWidth)).softmax(2).to_type(value.dtype);
            long split = prefix.size(2);
            var result = probs.narrow(2, 0, split).bmm(value)
                .add_(probs.narrow(2, split, length).bmm(values.narrow(1, start, length)));
            output.select(0, i).copy_(result.flatten());
        }
        return output.MoveToOuterDisposeScope();
    }
}
