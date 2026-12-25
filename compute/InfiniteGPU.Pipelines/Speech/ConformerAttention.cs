using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>The position table is shared by the layers of one acoustic window.</summary>
internal sealed class ConformerAttention
{
    private readonly ModelWeights _weights;
    private readonly WaveformConformer? _layout;
    private readonly Tensor? _positions;
    private readonly RotaryTable? _rotation;
    private readonly int _heads, _width, _tile;
    private readonly CancellationToken _ct;

    internal ConformerAttention(StageContext stage, Tensor input, int hidden, int heads, WaveformConformer? layout)
    {
        _weights = stage.Weights;
        _ct = stage.Cancellation;
        _heads = heads;
        _width = hidden / heads;
        _layout = layout;
        int length = checked((int)input.size(1));
        _tile = WaveformGeometry.QueryRows(length, heads);
        if (layout == null || layout.Position == "relative") _positions = RelativePositions(length, hidden);
        if (layout?.Position == "rotary")
        {
            var frequencies = new float[_width / 2];
            for (int i = 0; i < frequencies.Length; i++)
                frequencies[i] = (float)Math.Pow(layout.RotaryBase, -2d * i / _width);
            _rotation = new RotaryTable(frequencies, input, 0, length);
        }
    }

    private Tensor Heads(Tensor x) => x.view(1, -1, _heads, _width).transpose(1, 2);

    internal Tensor Transform(Tensor input, string path)
    {
        using var scope = NewDisposeScope();
        bool alternate = _layout != null;
        Tensor q, k, v;
        if (_rotation != null)
        {
            var rotated = _rotation.Rotate(Heads(input)).transpose(1, 2).reshape(input.shape);
            (q, k) = _weights.Pair(rotated, path + "linear_q", path + "linear_k");
            v = _weights.Linear(input, path + "linear_v");
        }
        else
        {
            (q, k, v) = alternate
                ? _weights.Triple(input, path + "linear_q", path + "linear_k", path + "linear_v")
                : _weights.Triple(input, path + "q_proj", path + "k_proj", path + "v_proj");
        }
        Func<long, long, Tensor>? bias = null;
        if (_positions is not null)
        {
            string prefix = path + (alternate ? "pos_bias_" : "bias_");
            var relative = Heads(q) + _weights[prefix + "v"].view(1, _heads, 1, _width);
            var position = _weights.Linear(_positions, path + (alternate ? "linear_pos" : "relative_k_proj"));
            var keys = Heads(position).transpose(-2, -1);
            bias = (first, rows) => ShiftedScores(relative, keys, first, rows);
            q = q + _weights[prefix + "u"].reshape(1, 1, -1);
        }
        if (_layout?.Position == "relative_key")
        {
            var query = Heads(q);
            int reach = checked((int)query.size(2) - 1);
            int left = Math.Min(_layout.Left, reach), right = Math.Min(_layout.Right, reach);
            var table = _weights.TableRows(path + "distance_embedding.weight", _layout.Left - left,
                checked(left + right + 1));
            bias = (first, rows) => LearnedScores(query, table, left, right, first, rows);
        }
        var context = Neural.AttentionRows(q, k, v, _heads, _tile, _ct, bias);
        return _weights.Linear(context, path + (alternate ? "linear_out" : "o_proj")).MoveToOuterDisposeScope();
    }

    internal static Tensor RelativePositions(long length, int width)
    {
        using var scope = NewDisposeScope();
        var axis = arange(length - 1, -length, -1, dtype: ScalarType.Float32).view(-1, 1);
        var rates = (arange(0, width, 2, dtype: ScalarType.Float32) * (-Math.Log(10000) / width)).exp();
        var angles = axis * rates;
        return stack([angles.sin(), angles.cos()], -1).reshape(1, 2 * length - 1, width).MoveToOuterDisposeScope();
    }

    internal static Tensor ShiftedScores(Tensor query, Tensor keys, long first, long rows) =>
        RelativeScores.Shifted(query, keys, first, rows);

    internal static Tensor LearnedScores(Tensor query, Tensor table, int left, int right, long first, long rows)
    {
        using var scope = NewDisposeScope();
        long length = query.size(2);
        // Dot once per distinct distance, then gather scores. No (rows, length, headWidth) embeddings.
        long before = Math.Min(left, first + rows - 1), after = Math.Min(right, length - 1 - first);
        var keys = table.narrow(0, left - before, before + 1 + after).transpose(0, 1);
        var scores = query.narrow(2, first, rows).matmul(keys).mul_(1 / Math.Sqrt(query.size(-1)));
        var offsets = arange(length, dtype: ScalarType.Int64) - arange(first, first + rows, dtype: ScalarType.Int64).view(-1, 1);
        var indices = offsets.clamp_(-before, after).add_(before).expand(1, query.size(1), rows, length);
        return scores.gather(-1, indices).MoveToOuterDisposeScope();
    }
}
