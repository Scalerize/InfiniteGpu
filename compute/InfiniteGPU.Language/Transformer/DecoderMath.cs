using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using RotaryEmbedding = InfiniteGPU.Compute.Operators.RotaryEmbedding;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

internal sealed class RotaryTable
{
    internal const int MaximumPrefixMaskBytes = PipelinePlanner.MaximumPrefixMaskBytes;
    public Tensor Cos { get; }
    public Tensor Sin { get; }
    public Tensor? Mask { get; }
    internal int AttentionRows { get; }
    internal int Window { get; }

    public static float[] Frequencies(TransformerShape shape, bool extended = false, RotaryFactors? stored = null)
    {
        int half = shape.RotaryChannels / 2;
        var result = new float[half];
        for (int i = 0; i < half; i++)
        {
            double frequency = 1 / Math.Pow(shape.Theta, (double)i / half);
            result[i] = (float)(shape.Scaling?.Frequency(shape, i, frequency, extended, stored) ?? frequency);
        }
        return result;
    }

    public RotaryTable(float[] frequencies, Tensor hidden, int position, int count, int[]? lengths = null,
        int window = 0, double scale = 1, int? cachedPrefix = null, RotaryTable? sharedMask = null, bool paged = false,
        int[]? coordinates = null, RotaryAxes? axes = null)
    {
        using var scope = NewDisposeScope();
        Window = window;
        int half = frequencies.Length;
        // Fill LibTorch storage directly. Frequencies are fixed for the lifetime of the stage.
        var host = empty(1, count, half, ScalarType.Float32, CPU);
        var angles = half == 0 ? Span<float>.Empty : MemoryMarshal.Cast<byte, float>(host.bytes);
        var device = hidden.device;
        var dtype = hidden.dtype;
        if (coordinates != null)
        {
            if (axes == null || lengths != null || coordinates.Length != 3L * count)
                throw new InvalidDataException("Invalid multiaxial position layout.");
            var axis = Enumerable.Range(0, half).Select(axes.Axis).ToArray();
            for (int t = 0; t < count; t++)
            {
                var row = angles.Slice(t * half, half);
                for (int i = 0; i < half; i++)
                    row[i] = frequencies[i] * coordinates[3 * t + axis[i]];
            }
        }
        else if (lengths is null)
        {
            FillRows(angles, frequencies, position, count);
        }
        else
        {
            // Every packed row starts at position zero and can only attend to its own causal prefix.
            var packed = sharedMask == null ? empty(count, count, ScalarType.Float32, CPU) : null;
            var mask = packed is null ? Span<float>.Empty : MemoryMarshal.Cast<byte, float>(packed.bytes);
            mask.Fill(float.NegativeInfinity);
            var start = 0;
            foreach (var length in lengths)
            {
                FillRows(angles[(start * half)..], frequencies, 0, length);
                for (var t = 0; !mask.IsEmpty && t < length; ++t)
                {
                    int left = window > 0 ? Math.Max(0, t + 1 - window) : 0;
                    mask.Slice((start + t) * count + start + left, t + 1 - left).Clear();
                }
                start += length;
            }
            if (packed is not null) Mask = packed.to(dtype, device).MoveToOuterDisposeScope();
        }
        var grid = hidden.is_cpu() ? host : host.to(device);
        Cos = grid.cos().to_type(dtype).MoveToOuterDisposeScope();
        Sin = grid.sin().to_type(dtype).MoveToOuterDisposeScope();
        if (scale != 1)
        {
            Cos.mul_(scale);
            Sin.mul_(scale);
        }
        // The paged kernel masks one block at a time and never materializes the prefix mask.
        if (paged) return;
        if (sharedMask != null)
        {
            if (sharedMask.Window != window) throw new InvalidDataException("Mismatched attention windows.");
            Mask = sharedMask.Mask;
            AttentionRows = sharedMask.AttentionRows;
            return;
        }
        // A rolling cache may contain only the most recent prefix. The angles above remain absolute.
        position = cachedPrefix ?? position;
        AttentionRows = count;
        if (lengths == null && (position != 0 || window > 0 && count > window) && count > 1)
        {
            int columns = checked(position + count);
            int bytes = dtype == ScalarType.BFloat16 ? 2 : 4;
            AttentionRows = Math.Clamp(MaximumPrefixMaskBytes / bytes / columns, 1, count);
            // Store only the last rows of the causal mask. Earlier tiles use the same diagonal
            // shifted horizontally, exposing exactly the prefix that exists at that position.
            if (AttentionRows > 1)
            {
                Mask = full(new long[] { AttentionRows, columns }, float.NegativeInfinity, dtype: dtype,
                    device: device).triu_(columns - AttentionRows + 1).MoveToOuterDisposeScope();
                if (window > 0 && window < columns)
                    Mask.add_(full_like(Mask, float.NegativeInfinity).tril_(columns - AttentionRows - window));
            }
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

    public Tensor Rotate(Tensor x) => Rotate(x, Cos, Sin);

    internal static Tensor Rotate(Tensor x, Tensor cos, Tensor sin)
    {
        using var scope = NewDisposeScope();
        long channels = 2 * cos.size(-1);
        var prefix = x.size(-1) == channels ? x : x.narrow(-1, 0, channels);
        var halves = prefix.chunk(2, -1);
        var (left, right) = RotaryEmbedding.Rotate(halves[0], halves[1], cos, sin,
            static (a, b) => a * b, static (a, b) => a - b, static (a, b) => a + b);
        return (x.size(-1) == channels ? cat([left, right], -1)
            : cat([left, right, x.narrow(-1, channels, x.size(-1) - channels)], -1)).MoveToOuterDisposeScope();
    }
}

internal sealed class DecoderBlock
{
    private readonly TransformerShape _shape;
    private readonly bool _adjacentRotary;
    private readonly DeltaAttention? _delta;
    private readonly LatentAttention? _latent;
    private readonly int _layer;
    private readonly ExpertFeedForward? _experts;
    private readonly Tensor? _inputNorm, _postNorm;
    private readonly ResidualMixer? _attentionStreams, _feedForwardStreams;
    private readonly LexicalEmbedding? _lexical;
    private readonly IndexedAttention? _index;
    private readonly Tensor? _attentionOutputNorm, _feedForwardOutputNorm;
    private readonly FrozenMatrix _q, _k, _v, _o, _gate, _up, _down, _qkv, _gateUp;
    private readonly Tensor? _inputBias, _postBias, _packedBias;
    private readonly double _queryScale = 1;
    private readonly Tensor? _qb, _kb, _vb, _ob, _gateBias, _upBias, _downBias, _qNorm, _kNorm;
    private readonly LowRankProjection? _qAdapter, _vAdapter;
    private readonly FusionPolicy _attention, _feedForward;
    private readonly AdaptiveMatrix? _matrix;
    private readonly IFrozenLinearDevice? _deviceExtension;

    public DecoderBlock(StageWeights weights, TransformerShape shape, int index, AdapterSet adapters,
        FusionPolicy attention, FusionPolicy feedForward, AdaptiveMatrix? matrix = null,
        IFrozenLinearDevice? deviceExtension = null, bool indexedRows = false)
    {
        _shape = shape;
        _adjacentRotary = weights.AdjacentRotary;
        _layer = index;
        _matrix = matrix;
        _deviceExtension = deviceExtension;
        var prefix = FormattableString.Invariant($"{shape.LayerRoot}layers.{index}.");
        _attention = attention;
        _feedForward = feedForward;
        bool ffnOnly = weights.TensorFollower && shape.Heads == 0;
        if (shape.Absolute is { } affine)
        {
            string layer = affine.Layer(index);
            if (!ffnOnly)
            {
                _inputNorm = weights[layer + "ln_1.weight"];
                _inputBias = weights[layer + "ln_1.bias"];
                _qkv = weights.Projection(layer + "attn.c_attn.weight", transpose: true);
                _packedBias = weights[layer + "attn.c_attn.bias"];
                _o = weights.Projection(layer + "attn.c_proj.weight", transpose: true);
                if (!weights.TensorFollower) _ob = weights[layer + "attn.c_proj.bias"];
            }
            _postNorm = weights[layer + "ln_2.weight"];
            _postBias = weights[layer + "ln_2.bias"];
            _gate = weights.Projection(layer + "mlp.c_fc.weight", transpose: true);
            _gateBias = weights[layer + "mlp.c_fc.bias"];
            _down = weights.Projection(layer + "mlp.c_proj.weight", transpose: true);
            if (!weights.TensorFollower) _downBias = weights[layer + "mlp.c_proj.bias"];
            _queryScale = (affine.ScaleAttention ? 1 : Math.Sqrt(shape.HeadWidth)) /
                (affine.ScaleByLayer ? index + 1 : 1);
            (_qAdapter, _vAdapter) = adapters.CreateLayer(shape, index);
            return;
        }
        if (deviceExtension == null)
        {
            _qkv = weights.PackedProjection(prefix + "self_attn.", attention: true);
            _gateUp = weights.PackedProjection(prefix + "mlp.", attention: false);
        }
        if (shape.Delta?.Streams is { } streams)
        {
            if (!weights.TensorFollower)
            {
                _attentionStreams = new(weights, prefix + "attn_hyper_connection.", shape.Width, streams.Count, shape.Epsilon);
                _feedForwardStreams = new(weights, prefix + "mlp_hyper_connection.", shape.Width, streams.Count, shape.Epsilon);
                if (streams.Lexical is { } lexical && lexical.Applies(index))
                    _lexical = new(weights, prefix, lexical, shape.Width, streams.Count, shape.Epsilon, indexedRows);
            }
        }
        else
        {
            if (!ffnOnly) _inputNorm = weights[prefix + "input_layernorm.weight"];
            if (shape.Residuals is { } residual)
            {
                if (!ffnOnly) _attentionOutputNorm = weights[prefix + "post_attention_layernorm.weight"];
                _postNorm = weights[prefix + "pre_feedforward_layernorm.weight"];
                _feedForwardOutputNorm = weights[prefix + "post_feedforward_layernorm.weight"];
                _queryScale = residual.QueryScale;
            }
            else _postNorm = weights[prefix + "post_attention_layernorm.weight"];
        }
        if (shape.Experts is { } experts && experts.Routed(index))
            _experts = new(weights, experts, index, matrix, deviceExtension, shape.LayerRoot);
        else
        {
            _gate = weights.Projection(prefix + "mlp.gate_proj.weight");
            _up = weights.Projection(prefix + "mlp.up_proj.weight");
            _down = weights.Projection(prefix + "mlp.down_proj.weight");
            if (deviceExtension == null && !_gateUp.Present && !shape.FeedForwardBias &&
                StackedProjectionRows.Local(_gate.Rows, _up.Rows) is { } pair)
                _gateUp = new(pair, false, weights.Gradient);
        }
        if (shape.Latent != null)
        {
            if (!ffnOnly) _latent = new(weights, shape, prefix + "self_attn.", index, matrix, deviceExtension);
            return;
        }
        if (shape.Delta is { } delta && delta.Recurrent(index))
        {
            if (ffnOnly) return;
            IGatedWeights source = adapters.Enabled ? new AdaptedWeights(weights, shape, new(index, 1), adapters) : weights;
            _delta = new DeltaAttention(source, prefix + "linear_attn.", delta, shape.Epsilon,
                weights.Gradient, weights.DeltaSegment);
            return;
        }
        if (!ffnOnly && shape.Delta is { Index: { } selection } indexed && indexed.Indexed(index))
            _index = new(weights, prefix + "self_attn.indexer.", selection, shape.Epsilon);
        if (shape.FeedForwardBias)
        {
            _gateBias = weights[prefix + "mlp.gate_proj.bias"];
            _upBias = weights[prefix + "mlp.up_proj.bias"];
            if (!weights.TensorFollower) _downBias = weights[prefix + "mlp.down_proj.bias"];
        }
        if (ffnOnly) return;
        _q = weights.Projection(prefix + "self_attn.q_proj.weight");
        _k = weights.Projection(prefix + "self_attn.k_proj.weight");
        _v = weights.Projection(prefix + "self_attn.v_proj.weight");
        _o = weights.Projection(prefix + "self_attn.o_proj.weight");
        if (deviceExtension == null && !_qkv.Present && !shape.AttentionBias && _v.Rows != null &&
            StackedProjectionRows.Local(_q.Rows, _k.Rows, _v.Rows) is { } triple)
            _qkv = new(triple, false, weights.Gradient);
        if (shape.AttentionBias)
        {
            _qb = weights[prefix + "self_attn.q_proj.bias"];
            _kb = weights[prefix + "self_attn.k_proj.bias"];
            _vb = weights[prefix + "self_attn.v_proj.bias"];
        }
        if (shape.QueryKeyNorm)
        {
            _qNorm = weights[prefix + "self_attn.q_norm.weight"];
            _kNorm = weights[prefix + "self_attn.k_norm.weight"];
        }
        if (shape.OutputBias) _ob = weights[prefix + "self_attn.o_proj.bias"];
        (_qAdapter, _vAdapter) = adapters.CreateLayer(shape, index);
    }

    private Tensor Project(Tensor input, FrozenMatrix weight, Tensor? bias, CancellationToken ct,
        ProjectionTiming? timing = null) =>
        weight.Project(input, bias, ct, _matrix, _deviceExtension, timing);

    private ProjectionTrial Profile(FusionPolicy policy, FrozenMatrix combined, Tensor input, int rows, int parts, long columns)
    {
        if (combined.Rows is StackedProjectionRows group && !group.Eligible(input)) return new(false);
        bool gradient = input.requires_grad && is_grad_enabled();
        bool measureDerivative = gradient && (combined.Rows != null || _matrix?.CanMeasure(new(rows, _shape.Width, columns)) == true);
        return policy.Begin(rows, parts, gradient, measureDerivative,
            combined.Rows == null ? ProjectionMode.Resident : ProjectionMode.Tiled);
    }

    private Tensor Normalize(Tensor value, Tensor scale, Tensor? bias) => bias is null
        ? Normalize(value, scale, _shape.Epsilon)
        : F.layer_norm(value, [(long)_shape.Width], scale, bias, _shape.Epsilon);

    public static Tensor Normalize(Tensor x, Tensor? weight, double epsilon)
    {
        if (RmsNormalization.TryForward(x, weight, epsilon, out var result)) return result;
        using var scope = NewDisposeScope();
        var dtype = x.dtype;
        var fp = dtype == ScalarType.Float32 ? x : x.to_type(ScalarType.Float32);
        var inverse = fp.square().mean([-1], keepdim: true).add_(epsilon).rsqrt_();
        var normalized = fp * inverse;
        if (dtype != ScalarType.Float32) normalized = normalized.to_type(dtype);
        // Only this fresh product is mutated. Never write into a residual, cache or frozen weight.
        return (weight is null ? normalized : normalized.mul_(weight)).MoveToOuterDisposeScope();
    }

    public Tensor Forward(Tensor input, RotaryTable? rotation, LayerCache? cache, int position, int count,
        CancellationToken ct = default, ReadOnlySpan<int> lexical = default, LatentState? latent = null)
    {
        using var scope = NewDisposeScope();
        if (_lexical != null) input = _lexical.Apply(input, lexical, cache?.Lexical, ct);
        Tensor residual, ffn;
        Tensor? injection = null;
        if (_attentionStreams != null)
        {
            var (mixed, weights) = _attentionStreams.Split(input, ct);
            var update = Attention(mixed, rotation, cache, position, count, ct);
            residual = ResidualMixer.Merge(input, update, weights);
            (ffn, injection) = _feedForwardStreams!.Split(residual, ct);
        }
        else
        {
            var normalized = Normalize(input, _inputNorm!, _inputBias);
            var update = _latent == null ? Attention(normalized, rotation, cache, position, count, ct) :
                _latent.Forward(normalized, rotation!, cache!, position, count, latent!, _layer, ct);
            residual = update.add_(input);
            ffn = Normalize(residual, _postNorm!, _postBias);
        }
        ct.ThrowIfCancellationRequested();
        Tensor merged = FeedForward(ffn, cache, count, ct);
        return (injection is null ? merged.add_(residual) : ResidualMixer.Merge(residual, merged, injection))
            .MoveToOuterDisposeScope();
    }

    // Tensor ranks share the full residual width. Attention and FFN use local projections
    // and local KV caches, but any final normalization must see the sum across all ranks.
    internal (Tensor Mixed, Tensor Residual, Tensor Injection) SplitStreams(Tensor state, bool attention,
        LayerCache cache, ReadOnlySpan<int> tokens, CancellationToken ct)
    {
        if (attention && _lexical != null) state = _lexical.Apply(state, tokens, cache.Lexical, ct);
        var (mixed, injection) = (attention ? _attentionStreams : _feedForwardStreams)!.Split(state, ct);
        return (mixed, state, injection);
    }

    private Tensor PreparePart(Tensor input, bool attention) => _shape.Delta?.Streams != null ? input :
        attention ? Normalize(input, _inputNorm!, _inputBias) : Normalize(input, _postNorm!, _postBias);

    internal Tensor AttentionPart(Tensor input, RotaryTable? rotation, LayerCache cache, int position, int count,
        LatentState? latent, bool leader, int[]? received, out int[]? selected, CancellationToken ct)
    {
        var normalized = PreparePart(input, true);
        selected = null;
        if (_latent != null)
        {
            var result = _latent.Forward(normalized, rotation!, cache, position, count, latent!, _layer, ct, received,
                wide: normalized.dtype == ScalarType.BFloat16 && TensorCalls.WideAttention(_shape, _layer));
            if (leader && latent!.Cycle == 0 && _shape.Latent!.Indexed(_layer)) selected = latent.Selection?.Indices;
            return result;
        }
        KeySelection? selection = null;
        if (_index != null)
        {
            selection = leader ? _index.Select(normalized, rotation!, cache, position, count, ct) :
                KeySelection.Receive(position, count, _shape.Delta!.Index!, received);
            if (leader) selected = selection?.Indices;
        }
        return Attention(normalized, rotation, cache, position, count, ct, partial: true, selection);
    }

    internal (Tensor Input, int[] Routes) Route(Tensor residual, CancellationToken ct)
    {
        var input = PreparePart(residual, false);
        return (input, _experts!.ExportRoutes(input, ct));
    }

    internal Tensor TrainingAttentionPart(Tensor input, RotaryTable rotation, int count, CancellationToken ct) =>
        Attention(PreparePart(input, true), rotation, null, 0, count, ct, partial: true);

    internal Tensor FeedForwardPart(Tensor input, LayerCache? cache, int count, int[]? routes, CancellationToken ct) =>
        routes != null ? _experts!.ForwardRouted(input, routes, ct) :
            FeedForward(PreparePart(input, false), cache, count, ct, partial: true);

    internal Tensor AddResidual(Tensor contribution, Tensor residual, bool attention)
    {
        var norm = attention ? _attentionOutputNorm : _feedForwardOutputNorm;
        return (norm is null ? contribution : Normalize(contribution, norm, _shape.Epsilon)).add_(residual);
    }

    private Tensor FeedForward(Tensor ffn, LayerCache? cache, int count, CancellationToken ct, bool partial = false)
    {
        using var scope = NewDisposeScope();
        if (_experts != null) return _experts.Forward(ffn, ct).MoveToOuterDisposeScope();
        if (_shape.Absolute is { } affine)
        {
            var inner = Pointwise.Activate(Project(ffn, _gate, _gateBias, ct), affine.Activation);
            return Project(inner, _down, _downBias, ct).MoveToOuterDisposeScope();
        }
        Tensor gate, up;
        var trial = _gateUp.Present && ffn.is_cpu()
            ? Profile(_feedForward, _gateUp, ffn, count, 2, 2L * _shape.Expansion)
            : new ProjectionTrial(_gateUp.Resident is not null);
        if (trial.Fused)
        {
            var pair = Project(ffn, _gateUp, null, ct, trial.Timing);
            if (pair.requires_grad)
            {
                var sections = pair.split([_shape.Expansion, _shape.Expansion], 1);
                (gate, up) = (sections[0], sections[1]);
            }
            else
            {
                gate = pair.narrow(1, 0, _shape.Expansion);
                up = pair.narrow(1, _shape.Expansion, _shape.Expansion);
            }
        }
        else
        {
            gate = Project(ffn, _gate, _gateBias, ct, trial.Timing);
            up = Project(ffn, _up, _upBias, ct, trial.Timing);
        }
        trial.End();
        string? activation = _shape.Experts?.Activation ?? _shape.Residuals?.Activation;
        var activated = activation is not (null or "silu")
            ? Pointwise.Activate(gate, activation) * up
            : cache is null ? F.silu(gate) * up : gate.silu_().mul_(up);
        var down = Project(activated, _down, _downBias, ct);
        if (!partial && _feedForwardOutputNorm is not null) down = Normalize(down, _feedForwardOutputNorm, _shape.Epsilon);
        return down.MoveToOuterDisposeScope();
    }

    private Tensor Attention(Tensor x, RotaryTable? rotation, LayerCache? cache, int position, int count,
        CancellationToken ct, bool partial = false, KeySelection? selection = null)
    {
        using var scope = NewDisposeScope();
        bool wide = partial && x.dtype == ScalarType.BFloat16 && TensorCalls.WideAttention(_shape, _layer);
        if (_delta != null) return _delta.Transform(x, cache, ct, wide).MoveToOuterDisposeScope();
        ArgumentNullException.ThrowIfNull(rotation);
        Tensor q, k, v;
        // A checkpoint can store a single packed projection with no separate
        // alternatives. The row reader is then required even on an unfused device.
        int projected = _shape.ProjectedQueryWidth;
        var trial = _qkv.Present && _q.Present && x.is_cpu()
            ? Profile(_attention, _qkv, x, count, 3, projected + 2L * _shape.KeyValueWidth)
            : new ProjectionTrial(_qkv.Resident is not null || _qkv.Present && !_q.Present);
        if (trial.Fused)
        {
            var all = Project(x, _qkv, _packedBias, ct, trial.Timing);
            if (all.requires_grad)
            {
                // Split has one concatenating backward. Three narrow views each need a padded gradient.
                var sections = all.split([projected, _shape.KeyValueWidth, _shape.KeyValueWidth], 1);
                (q, k, v) = (sections[0], sections[1], sections[2]);
            }
            else
            {
                q = all.narrow(1, 0, projected);
                k = all.narrow(1, projected, _shape.KeyValueWidth);
                v = all.narrow(1, (long)projected + _shape.KeyValueWidth, _shape.KeyValueWidth);
            }
        }
        else
        {
            q = Project(x, _q, _qb, ct, trial.Timing);
            k = Project(x, _k, _kb, ct, trial.Timing);
            v = Project(x, _v, _vb, ct, trial.Timing);
        }
        trial.End();
        if (_qAdapter is not null && _vAdapter is not null)
        {
            var dtype = x.dtype;
            var fp32 = dtype == ScalarType.Float32 ? x : x.to_type(ScalarType.Float32);
            var update = _qAdapter.Forward(fp32, dtype);
            // Adapters always use the source model's half-vector order. An adjacent-pair archive
            // permutes the frozen query rows, so put the update into that order before addition.
            if (_adjacentRotary)
                update = update.view(count, _shape.Heads, 2, -1).transpose(2, 3).reshape(count, _shape.QueryWidth);
            q = q + update;
            v = v + _vAdapter.Forward(fp32, dtype);
        }

        Tensor? outputGate = null;
        if (_shape.Delta != null)
        {
            q = q.view(count, _shape.Heads, 2 * _shape.HeadWidth);
            outputGate = q.narrow(2, _shape.HeadWidth, _shape.HeadWidth).reshape(count, _shape.QueryWidth);
            q = q.narrow(2, 0, _shape.HeadWidth);
        }
        else q = q.view(count, _shape.Heads, _shape.HeadWidth);
        k = k.view(count, _shape.KeyValueHeads, _shape.HeadWidth);
        if (_qNorm is not null && _kNorm is not null)
        {
            q = Normalize(q, _qNorm, _shape.Epsilon);
            k = Normalize(k, _kNorm, _shape.Epsilon);
        }
        if (_adjacentRotary)
        {
            // Convert adjacent GGML pairs to the half-vector convention used by RotaryTable.
            q = q.view(count, _shape.Heads, -1, 2).transpose(2, 3).reshape(count, _shape.Heads, _shape.HeadWidth);
            k = k.view(count, _shape.KeyValueHeads, -1, 2).transpose(2, 3).reshape(count, _shape.KeyValueHeads, _shape.HeadWidth);
        }
        q = q.transpose(0, 1);
        k = k.transpose(0, 1);
        if (_shape.Absolute == null)
        {
            q = rotation.Rotate(q);
            k = rotation.Rotate(k);
        }
        if (_queryScale != 1) q = q * _queryScale;
        v = v.view(count, _shape.KeyValueHeads, _shape.HeadWidth).transpose(0, 1);
        if (!partial) selection = _index?.Select(x, rotation, cache, position, count, ct);
        var combined = selection != null
            ? _index!.Attend(selection, q, k, v, _shape, cache, position, count, ct)
            : Grouped(q, k, v, rotation, _shape, cache, position, count, ct);
        if (outputGate is not null) combined.mul_(outputGate.sigmoid());
        var contribution = wide ? _o.PartialSum(combined, _ob, ct) : Project(combined, _o, _ob, ct);
        if (!partial && _attentionOutputNorm is not null) contribution = Normalize(contribution, _attentionOutputNorm, _shape.Epsilon);
        return contribution.MoveToOuterDisposeScope();
    }

    internal static Tensor Grouped(Tensor q, Tensor k, Tensor v, RotaryTable rotation, TransformerShape shape,
        LayerCache? cache, int position, int count, CancellationToken ct)
    {
        if (cache?.Pages is { } pages) return pages.Attend(q, k, v, shape, position, count, ct);
        if (cache is not null)
        {
            (k, v) = cache.Append(k, v, position, count);
            position = checked((int)k.size(1) - count);
        }
        if (cache is not null && ShortAttention.Prefer(shape, count, position + count) &&
            q.is_cpu() && q.dtype == ScalarType.Float32 && !is_grad_enabled())
            return ShortAttention.Forward(q, k, v, shape, rotation.Window, ct);
        var group = shape.Heads / shape.KeyValueHeads;
        Tensor combined;
        if (count == 1)
        {
            // All queries have the same valid prefix. Fold their group into the sequence dimension
            // to reuse each resident KV head without a broadcast or a copy of the complete context.
            if (rotation.Window > 0 && k.size(1) > rotation.Window)
            {
                k = k.narrow(1, k.size(1) - rotation.Window, rotation.Window);
                v = v.narrow(1, v.size(1) - rotation.Window, rotation.Window);
            }
            if (shape.Residuals?.AttentionCap is { } cap)
                return ScoreCap.Attention(q.view(shape.KeyValueHeads, group, 1, shape.HeadWidth),
                    k.unsqueeze(1), v.unsqueeze(1), null, false, cap).reshape(1, shape.QueryWidth);
            var queries = q.view(1, shape.KeyValueHeads, group, shape.HeadWidth);
            combined = F.scaled_dot_product_attention(queries, k.unsqueeze(0), v.unsqueeze(0))
                .reshape(1, shape.QueryWidth);
        }
        else
        {
            // Equal head counts enable native fused attention. expand creates stride-zero views,
            // while letting SDPA broadcast singleton heads can materialize full repeated K/V.
            var queries = q.view(shape.KeyValueHeads, group, count, shape.HeadWidth);
            var keys = k.unsqueeze(1);
            var values = v.unsqueeze(1);
            if (group > 1 && shape.Residuals?.AttentionCap == null)
            {
                keys = keys.expand(-1, group, -1, -1);
                values = values.expand(-1, group, -1, -1);
            }
            combined = Attend(queries, keys, values, rotation, shape, position, count, ct);
        }
        return combined;
    }

    internal static Tensor Attend(Tensor queries, Tensor keys, Tensor values, RotaryTable rotation,
        TransformerShape shape, int position, int count, CancellationToken ct)
    {
        int rows = rotation.AttentionRows;
        if (rows == count)
        {
            var attended = ScoreCap.Attention(queries, keys, values, rotation.Mask,
                rotation.Mask is null && position == 0, shape.Residuals?.AttentionCap);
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
            int left = rotation.Window > 0 ? Math.Max(0, position + start + 1 - rotation.Window) : 0;
            var mask = rotation.Mask?.narrow(0, 0, length).narrow(1, count - rows - start + left, columns - left);
            var part = ScoreCap.Attention(queries.narrow(2, start, length),
                keys.narrow(2, left, columns - left), values.narrow(2, left, columns - left), mask, false,
                shape.Residuals?.AttentionCap);
            output.narrow(0, start, length).copy_(part.reshape(shape.Heads, length, shape.HeadWidth).transpose(0, 1));
            start += length;
        }
        return result;
    }
}
