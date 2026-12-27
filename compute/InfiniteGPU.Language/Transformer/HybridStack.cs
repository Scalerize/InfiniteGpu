using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Interleaved gated depthwise convolutions and grouped attention over a sequence or a grid of patches.</summary>
internal sealed class HybridStack(IGatedWeights weights, string prefix, HybridGeometry model)
{
    private readonly TransformerShape _shape = AttentionShape(model);
    private readonly Dictionary<char, float[]> _frequencies = [];

    internal static TransformerShape AttentionShape(HybridGeometry model) =>
        new(model.Layers, model.Width, model.Expansion, model.Heads, model.KeyValueHeads, model.HeadWidth,
            2, model.Positions, false, false, model.Theta, model.Epsilon, QueryKeyNorm: true);

    internal Tensor FinalNorm(Tensor x) => Normalize(x, prefix + "embedding_norm");
    private Tensor Normalize(Tensor x, string name) => DecoderBlock.Normalize(x, weights[name + ".weight"], model.Epsilon);

    internal Tensor TransformCausal(Tensor input, LayerRange layers, int tile, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tile);
        int count = checked((int)input.size(0));
        if (count <= tile) return Transform(input, layers, 0, null, ct);
        layers.Validate(model.Layers);
        using var scope = NewDisposeScope();
        var output = empty_like(input);
        // A complete sequence needs one layer's history at a time. Once the causal operator has
        // captured a tile's context, its rows can be overwritten in our private output buffer.
        for (int i = layers.Start; i < layers.End; ++i)
        {
            var layer = new LayerRange(i, 1);
            using var state = new HybridState(model, layer, count);
            while (state.Length < count)
            {
                using var block = NewDisposeScope();
                int first = state.Length, length = Math.Min(tile, count - first);
                var target = output.narrow(0, first, length);
                var source = i == layers.Start ? input.narrow(0, first, length) : target;
                target.copy_(Transform(source, layer, first, state, ct));
            }
        }
        return output.MoveToOuterDisposeScope();
    }

    internal Tensor Transform(Tensor input, LayerRange layers, int position, HybridState? state, CancellationToken ct,
        bool causal = true, int height = 0, int width = 0, int chunkRows = int.MaxValue, int[]? lengths = null)
    {
        using var scope = NewDisposeScope();
        layers.Validate(model.Layers);
        if (input.shape is not [var rows, var channels] || rows is < 1 or > int.MaxValue || channels != model.Width ||
            position < 0 || rows > model.Positions - position || chunkRows < 1 || state is null && position != 0 ||
            !causal && state != null || model.Axial && (causal || height < 1 || width < 1 ||
                height % model.SpatialMerge != 0 || width % model.SpatialMerge != 0 || rows % ((long)height * width) != 0))
            throw new InvalidDataException("Invalid hybrid block input.");
        int count = (int)rows;
        state?.Validate(model, layers, position, count);
        var tables = new Dictionary<char, RotaryTable>();
        AxialRotation? axial = null;
        var x = input;
        for (int i = layers.Start; i < layers.End; ++i)
        {
            ct.ThrowIfCancellationRequested();
            char op = model.Operators[i];
            RotaryTable? table = null;
            if (op != 'c')
            {
                if (model.Axial) axial ??= new(model, height, width, x);
                else if (!tables.TryGetValue(op, out table))
                {
                    table = Rotation(x, i, position, state, lengths);
                    tables.Add(op, table);
                }
            }
            var next = Block(x, i, position, state, causal, height, width, table, axial, chunkRows, lengths, ct);
            if (i > layers.Start) x.Dispose();
            x = next;
        }
        state?.Advance(count);
        return x.MoveToOuterDisposeScope();
    }

    private RotaryTable Rotation(Tensor input, int layer, int position, HybridState? state, int[]? lengths)
    {
        int window = model.WindowFor(layer);
        int retained = window > 0 ? Math.Min(window - 1, position) : position;
        return new(Frequencies(model.Operators[layer]), input, position, checked((int)input.size(0)), lengths, window,
            cachedPrefix: retained, paged: state?.Attention(layer)?.Pages != null);
    }

    private float[] Frequencies(char op)
    {
        if (_frequencies.TryGetValue(op, out var frequencies)) return frequencies;
        double theta = op == 's' ? model.SlidingTheta : model.Theta;
        double fraction = op == 's' ? model.SlidingFraction : model.RotaryFraction;
        frequencies = RotaryTable.Frequencies(_shape with { Theta = theta });
        // Fractional rotary attention preserves the full-head frequency stride and leaves both tails unrotated.
        frequencies.AsSpan((int)(model.HeadWidth * fraction) / 2).Clear();
        _frequencies.Add(op, frequencies);
        return frequencies;
    }

    private Tensor Block(Tensor x, int layer, int position, HybridState? state, bool causal, int height, int width,
        RotaryTable? table, AxialRotation? axial, int chunkRows, int[]? lengths, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        string root = prefix + $"layers.{layer}.";
        var partial = ProjectOperator(x, root, layer, position, state, causal, height, width, table, axial, chunkRows, lengths, ct);
        var y = PostNorm(partial, root, true).add_(x);
        // Backward needs the normalized input's original residual. Training batches already fit one tile.
        if (y.requires_grad)
            return (y + FeedForward(y, root, ct)).MoveToOuterDisposeScope();
        long length = y.size(0);
        for (long offset = 0; offset < length; offset += chunkRows)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            var part = y.narrow(0, offset, Math.Min(chunkRows, length - offset));
            part.add_(FeedForward(part, root, ct));
        }
        return y.MoveToOuterDisposeScope();
    }

    internal Tensor OperatorPart(Tensor input, int layer, int position, HybridState? state, CancellationToken ct,
        int[]? lengths = null)
    {
        using var scope = NewDisposeScope();
        var table = model.Operators[layer] == 'c' ? null : Rotation(input, layer, position, state, lengths);
        return ProjectOperator(input, prefix + $"layers.{layer}.", layer, position, state, true,
            0, 0, table, null, int.MaxValue, lengths, ct).MoveToOuterDisposeScope();
    }

    private Tensor ProjectOperator(Tensor input, string root, int layer, int position, HybridState? state,
        bool causal, int height, int width, RotaryTable? table, AxialRotation? axial, int chunkRows, int[]? lengths,
        CancellationToken ct)
    {
        using var normalized = Normalize(input, root + "operator_norm");
        return model.Operators[layer] == 'c'
            ? Convolve(normalized, root + "conv.", layer, state, height, width, lengths, ct)
            : Attention(normalized, root + "self_attn.", layer, position, state, causal, height, width, table, axial, chunkRows, ct);
    }

    internal Tensor AddResidual(Tensor sum, Tensor residual, int layer, bool self) =>
        PostNorm(sum, prefix + $"layers.{layer}.", self).add_(residual);

    private Tensor PostNorm(Tensor sum, string root, bool self) => model.SandwichNorm
        ? Normalize(sum, root + (self ? "post_operator_norm" : "post_ffn_norm")) : sum;

    internal Tensor FeedForwardPart(Tensor input, int layer, CancellationToken ct) =>
        ProjectFeedForward(input, prefix + $"layers.{layer}.", ct);

    private Tensor FeedForward(Tensor input, string root, CancellationToken ct) =>
        PostNorm(ProjectFeedForward(input, root, ct), root, false);

    private Tensor ProjectFeedForward(Tensor input, string root, CancellationToken ct)
    {
        var hidden = Normalize(input, root + "ffn_norm");
        var (gate, up) = weights.Pair(hidden, root + "feed_forward.w1", root + "feed_forward.w3", ct);
        var activated = gate.requires_grad ? F.silu(gate) * up : gate.silu_().mul_(up);
        return weights.Project(activated, root + "feed_forward.w2", ct);
    }

    private Tensor Convolve(Tensor x, string path, int layer, HybridState? state, int height, int width,
        int[]? lengths, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var parts = weights.Project(x, path + "in_proj", ct).chunk(3, -1);
        var gated = parts[0] * parts[2];
        // A tensor rank owns the same interval of each band. Its convolution
        // and causal history both use those channels, independent of residual width.
        int channels = checked((int)gated.size(-1));
        string kernel = path + (model.Axial ? "spatial_conv" : "conv");
        var filter = weights[kernel + ".weight"];
        if (model.ChannelsLast) filter = filter.view(channels, 1, model.Kernel);
        var bias = model.ConvolutionBias ? weights[kernel + ".bias"] : null;
        Tensor y;
        if (model.Axial)
        {
            int m = model.SpatialMerge, h = height / m, w = width / m;
            var grid = gated.view(-1, h, w, m, m, model.Width).permute(0, 5, 1, 3, 2, 4)
                .reshape(-1, model.Width, height, width);
            int pad = model.Kernel / 2;
            var filtered = F.conv2d(grid, filter, bias, [1, 1], [pad, pad], groups: model.Width);
            y = filtered.view(-1, model.Width, h, m, w, m).permute(0, 2, 4, 3, 5, 1).reshape(-1, model.Width);
        }
        else if (lengths != null && model.Kernel > 1)
            y = ConvolveSegments(gated, filter, bias, lengths, ct);
        else
        {
            var sequence = state?.Signal(layer, gated) ?? gated;
            long left = model.Kernel - 1L + x.size(0) - sequence.size(0);
            if (left > 0) sequence = F.pad(sequence, new long[] { 0, 0, left, 0 });
            if (CausalConvolution.TryForward(sequence, filter.squeeze(1), bias, null, ct, out var direct))
                y = direct;
            else if (x.size(0) == 1)
            {
                // A single output row is a depthwise dot product. Skip convolution dispatch for each decoded token.
                y = (sequence * filter.squeeze(1).transpose(0, 1)).sum(0, keepdim: true);
                if (bias is not null) y.add_(bias);
            }
            else y = F.conv1d(sequence.transpose(0, 1).unsqueeze(0), filter, bias, groups: channels)
                .squeeze(0).transpose(0, 1);
        }
        var output = y.requires_grad ? y * parts[1] : y.mul_(parts[1]);
        return weights.Project(output, path + "out_proj", ct).MoveToOuterDisposeScope();
    }

    // Keep dense projections packed. Only the short causal filter needs independent histories.
    private Tensor ConvolveSegments(Tensor input, Tensor filter, Tensor? bias, int[] lengths, CancellationToken ct)
    {
        var results = new List<Tensor>();
        int channels = checked((int)input.size(-1));
        int offset = 0;
        for (int i = 0; i < lengths.Length;)
        {
            ct.ThrowIfCancellationRequested();
            int length = lengths[i], start = i++;
            while (i < lengths.Length && lengths[i] == length) i++;
            int rows = checked((i - start) * length);
            var sequences = input.narrow(0, offset, rows).view(i - start, length, channels).transpose(1, 2);
            var values = F.conv1d(sequences, filter, bias, padding: model.Kernel - 1, groups: channels);
            results.Add(values.narrow(2, 0, length).transpose(1, 2).reshape(rows, channels));
            offset += rows;
        }
        return results.Count == 1 ? results[0] : cat(results.ToArray(), 0);
    }

    private Tensor Attention(Tensor hidden, string path, int layer, int position, HybridState? state, bool causal,
        int height, int width, RotaryTable? table, AxialRotation? axial, int chunkRows, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int n = checked((int)hidden.size(0));
        var (queries, keys, values) = weights.Triple(hidden, path + "q_proj", path + "k_proj", path + "v_proj", ct);
        Tensor Split(Tensor input, int heads) => input.view(n, heads, model.HeadWidth).transpose(0, 1);
        string norm = model.Gated ? "_norm" : "_layernorm";
        var q = Normalize(Split(queries, model.Heads), path + "q" + norm);
        var k = Normalize(Split(keys, model.KeyValueHeads), path + "k" + norm);
        var v = Split(values, model.KeyValueHeads);
        q = axial?.Rotate(q) ?? table!.Rotate(q);
        k = axial?.Rotate(k) ?? table!.Rotate(k);
        Tensor attended;
        if (!causal)
            attended = Bidirectional(q, k, v, model.Axial ? checked(height * width) : n,
                model.Axial ? Math.Min(chunkRows, checked(2 * model.HeadWidth)) : chunkRows, ct);
        else attended = DecoderBlock.Grouped(q, k, v, table!, _shape, state?.Attention(layer), position, n, ct);
        if (model.Gated)
        {
            var gate = weights.Project(hidden, path + "gate_proj", ct).sigmoid_().unsqueeze(2);
            var heads = attended.view(n, model.Heads, model.HeadWidth);
            if (attended.requires_grad) attended = (heads * gate).reshape(n, -1);
            else heads.mul_(gate);
        }
        return weights.Project(attended, path + (model.Gated ? "o_proj" : "out_proj"), ct).MoveToOuterDisposeScope();
    }

    private Tensor Bidirectional(Tensor q, Tensor k, Tensor v, int length, int rows, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int groups = model.Heads / model.KeyValueHeads, d = model.HeadWidth;
        long count = q.size(1);
        var result = empty(count, model.Heads, d, q.dtype, q.device);
        for (long frame = 0; frame < count; frame += length)
        {
            using var sample = NewDisposeScope();
            Tensor Expand(Tensor x) => x.narrow(1, frame, length).unsqueeze(1).expand(-1, groups, -1, -1);
            var keys = Expand(k);
            var values = Expand(v);
            // Tile only the query rows. The softmax for each patch still covers the full frame.
            for (long first = 0; first < length; first += rows)
            {
                ct.ThrowIfCancellationRequested();
                using var tile = NewDisposeScope();
                long n = Math.Min(rows, length - first);
                var query = q.narrow(1, frame + first, n).view(model.KeyValueHeads, groups, n, d);
                var y = F.scaled_dot_product_attention(query, keys, values);
                result.narrow(0, frame + first, n).copy_(y.reshape(model.Heads, n, d).transpose(0, 1));
            }
        }
        return result.view(count, _shape.QueryWidth).MoveToOuterDisposeScope();
    }
}
