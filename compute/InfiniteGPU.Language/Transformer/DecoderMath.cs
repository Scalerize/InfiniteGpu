using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

internal sealed class RotaryTable
{
    internal const int MaximumPrefixMaskBytes = 8 << 20;
    public Tensor Cos { get; }
    public Tensor Sin { get; }
    public Tensor? Mask { get; }
    internal int AttentionRows { get; }

    public static float[] Frequencies(TransformerShape shape)
    {
        int half = shape.HeadWidth / 2;
        var result = new float[half];
        for (int i = 0; i < half; i++)
            result[i] = (float)(1 / Math.Pow(shape.Theta, (double)i / half));
        return result;
    }

    public RotaryTable(float[] frequencies, Tensor hidden, int position, int count, int[]? lengths = null)
    {
        using var scope = NewDisposeScope();
        int half = frequencies.Length;
        // Fill LibTorch storage directly. Frequencies are fixed for the lifetime of the stage.
        var host = empty(1, count, half, ScalarType.Float32, CPU);
        var angles = MemoryMarshal.Cast<byte, float>(host.bytes);
        var device = hidden.device;
        var dtype = hidden.dtype;
        if (lengths is null)
        {
            FillRows(angles, frequencies, position, count);
        }
        else
        {
            // Every packed row starts at position zero and can only attend to its own causal prefix.
            var packed = empty(count, count, ScalarType.Float32, CPU);
            var mask = MemoryMarshal.Cast<byte, float>(packed.bytes);
            mask.Fill(float.NegativeInfinity);
            var start = 0;
            foreach (var length in lengths)
            {
                FillRows(angles[(start * half)..], frequencies, 0, length);
                for (var t = 0; t < length; ++t)
                    mask.Slice((start + t) * count + start, t + 1).Clear();
                start += length;
            }
            Mask = packed.to(dtype, device).MoveToOuterDisposeScope();
        }
        var grid = hidden.is_cpu() ? host : host.to(device);
        Cos = grid.cos().to_type(dtype).MoveToOuterDisposeScope();
        Sin = grid.sin().to_type(dtype).MoveToOuterDisposeScope();
        AttentionRows = count;
        if (position != 0 && count > 1)
        {
            int columns = checked(position + count);
            int bytes = dtype == ScalarType.BFloat16 ? 2 : 4;
            AttentionRows = Math.Clamp(MaximumPrefixMaskBytes / bytes / columns, 1, count);
            // Store only the last rows of the causal mask. Earlier tiles use the same diagonal
            // shifted horizontally, exposing exactly the prefix that exists at that position.
            if (AttentionRows > 1)
                Mask = full(new long[] { AttentionRows, columns }, float.NegativeInfinity, dtype: dtype,
                    device: device).triu_(columns - AttentionRows + 1).MoveToOuterDisposeScope();
        }
    }

    private static void FillRows(Span<float> angles, ReadOnlySpan<float> frequencies, int start, int count)
    {
        for (int t = 0; t < count; t++)
        {
            var row = angles.Slice(t * frequencies.Length, frequencies.Length);
            for (int i = 0; i < row.Length; i++) row[i] = frequencies[i] * (start + t);
        }
    }

    public Tensor Rotate(Tensor x)
    {
        using var scope = NewDisposeScope();
        var halves = x.chunk(2, -1);
        return cat(new Tensor[] { halves[0] * Cos - halves[1] * Sin, halves[1] * Cos + halves[0] * Sin }, -1)
            .MoveToOuterDisposeScope();
    }
}

internal sealed class DecoderBlock
{
    private readonly TransformerShape _shape;
    private readonly Tensor _inputNorm, _postNorm;
    private readonly Tensor _q, _k, _v, _o, _gate, _up, _down;
    private readonly Tensor? _qb, _kb, _vb;
    private readonly LowRankProjection? _qAdapter, _vAdapter;
    private readonly IFrozenLinearDevice? _deviceExtension;

    public DecoderBlock(StageWeights weights, TransformerShape shape, int index, AdapterSet adapters,
        IFrozenLinearDevice? deviceExtension = null)
    {
        _shape = shape;
        _deviceExtension = deviceExtension;
        var prefix = $"model.layers.{index}.";
        _inputNorm = weights[prefix + "input_layernorm.weight"];
        _postNorm = weights[prefix + "post_attention_layernorm.weight"];
        _q = weights[prefix + "self_attn.q_proj.weight"];
        _k = weights[prefix + "self_attn.k_proj.weight"];
        _v = weights[prefix + "self_attn.v_proj.weight"];
        _o = weights[prefix + "self_attn.o_proj.weight"];
        if (shape.AttentionBias)
        {
            _qb = weights[prefix + "self_attn.q_proj.bias"];
            _kb = weights[prefix + "self_attn.k_proj.bias"];
            _vb = weights[prefix + "self_attn.v_proj.bias"];
        }
        _gate = weights[prefix + "mlp.gate_proj.weight"];
        _up = weights[prefix + "mlp.up_proj.weight"];
        _down = weights[prefix + "mlp.down_proj.weight"];
        _qAdapter = adapters.Create(prefix + "self_attn.q_proj", index * 2, shape.Width, shape.QueryWidth);
        _vAdapter = adapters.Create(prefix + "self_attn.v_proj", index * 2 + 1, shape.Width, shape.KeyValueWidth);
    }

    private Tensor Project(Tensor input, Tensor weight, Tensor? bias = null) =>
        FrozenLinear.Project(input, weight, bias, _deviceExtension);

    public static Tensor Normalize(Tensor x, Tensor weight, double epsilon)
    {
        using var scope = NewDisposeScope();
        var dtype = x.dtype;
        var fp = dtype == ScalarType.Float32 ? x : x.to_type(ScalarType.Float32);
        var inverse = fp.square().mean([-1], keepdim: true).add_(epsilon).rsqrt_();
        var normalized = fp * inverse;
        if (dtype != ScalarType.Float32) normalized = normalized.to_type(dtype);
        // Only this fresh product is mutated. Never write into a residual, cache or frozen weight.
        return normalized.mul_(weight).MoveToOuterDisposeScope();
    }

    public Tensor Forward(Tensor input, RotaryTable rotation, LayerCache? cache, int position, int count,
        CancellationToken ct = default)
    {
        using var scope = NewDisposeScope();
        var residual = Attention(input, rotation, cache, position, count, ct);
        ct.ThrowIfCancellationRequested();
        var ffn = Normalize(residual, _postNorm, _shape.Epsilon);
        var gate = Project(ffn, _gate);
        var up = Project(ffn, _up);
        var activated = cache is null ? F.silu(gate) * up : gate.silu_().mul_(up);
        return Project(activated, _down).add_(residual).MoveToOuterDisposeScope();
    }

    private Tensor Attention(Tensor input, RotaryTable rotation, LayerCache? cache, int position, int count,
        CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var x = Normalize(input, _inputNorm, _shape.Epsilon);
        var q = Project(x, _q, _qb);
        var k = Project(x, _k, _kb);
        var v = Project(x, _v, _vb);
        if (_qAdapter is not null && _vAdapter is not null)
        {
            var dtype = x.dtype;
            var fp32 = dtype == ScalarType.Float32 ? x : x.to_type(ScalarType.Float32);
            q = q + _qAdapter.Forward(fp32, dtype);
            v = v + _vAdapter.Forward(fp32, dtype);
        }

        q = rotation.Rotate(q.view(count, _shape.Heads, _shape.HeadWidth).transpose(0, 1));
        k = rotation.Rotate(k.view(count, _shape.KeyValueHeads, _shape.HeadWidth).transpose(0, 1));
        v = v.view(count, _shape.KeyValueHeads, _shape.HeadWidth).transpose(0, 1);
        if (cache is not null) (k, v) = cache.Append(k, v, position, count);
        var group = _shape.Heads / _shape.KeyValueHeads;
        Tensor combined;
        if (count == 1)
        {
            // All queries have the same valid prefix. Fold their group into the sequence dimension
            // to reuse each resident KV head without a broadcast or a copy of the complete context.
            var queries = q.view(1, _shape.KeyValueHeads, group, _shape.HeadWidth);
            combined = F.scaled_dot_product_attention(queries, k.unsqueeze(0), v.unsqueeze(0))
                .reshape(1, _shape.QueryWidth);
        }
        else
        {
            // Equal head counts enable native fused attention. expand creates stride-zero views,
            // while letting SDPA broadcast singleton heads can materialize full repeated K/V.
            var queries = q.view(_shape.KeyValueHeads, group, count, _shape.HeadWidth);
            var keys = k.unsqueeze(1);
            var values = v.unsqueeze(1);
            if (group > 1)
            {
                keys = keys.expand(-1, group, -1, -1);
                values = values.expand(-1, group, -1, -1);
            }
            combined = Attend(queries, keys, values, rotation, _shape, position, count, ct);
        }
        return Project(combined, _o).add_(input).MoveToOuterDisposeScope();
    }

    internal static Tensor Attend(Tensor queries, Tensor keys, Tensor values, RotaryTable rotation,
        TransformerShape shape, int position, int count, CancellationToken ct)
    {
        int rows = rotation.AttentionRows;
        if (rows == count)
        {
            var attended = F.scaled_dot_product_attention(queries, keys, values, rotation.Mask,
                0, rotation.Mask is null && position == 0);
            return attended.reshape(shape.Heads, count, shape.HeadWidth)
                .transpose(0, 1).reshape(count, shape.QueryWidth);
        }

        // Only inference with a cached prefix reaches this path. Split the query dimension,
        // never the softmax dimension. Each query keeps access to its full causal history.
        var result = empty(count, shape.QueryWidth, queries.dtype, queries.device);
        var output = result.view(count, shape.Heads, shape.HeadWidth);
        // A short first tile leaves the final full tile aligned with the stored diagonal.
        for (int start = 0, length = 1 + (count - 1) % rows; start < count; length = rows)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int columns = position + start + length;
            var mask = rotation.Mask?.narrow(0, 0, length).narrow(1, count - rows - start, columns);
            var part = F.scaled_dot_product_attention(queries.narrow(2, start, length),
                keys.narrow(2, 0, columns), values.narrow(2, 0, columns), mask);
            output.narrow(0, start, length).copy_(part.reshape(shape.Heads, length, shape.HeadWidth).transpose(0, 1));
            start += length;
        }
        return result;
    }
}
