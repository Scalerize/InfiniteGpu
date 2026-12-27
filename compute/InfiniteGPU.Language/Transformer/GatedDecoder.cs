using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal interface IGatedWeights
{
    Tensor this[string name] { get; }
    Tensor Project(Tensor input, string name, CancellationToken ct);
    Tensor PartialSum(Tensor input, string name, CancellationToken ct) =>
        throw new NotSupportedException("A mixed-precision reduction requires tensor decoder weights.");
    (Tensor, Tensor) Pair(Tensor input, string first, string second, CancellationToken ct) =>
        (Project(input, first, ct), Project(input, second, ct));
    (Tensor, Tensor, Tensor) Triple(Tensor input, string first, string second, string third, CancellationToken ct) =>
        (Project(input, first, ct), Project(input, second, ct), Project(input, third, ct));
}

/// <summary>Inference over the same GQA cache and grouped attention kernel as other rotary decoders.</summary>
internal sealed class GatedDecoder(IGatedWeights weights, GatedTextGeometry text, TransformerShape? local = null)
{
    private readonly TransformerShape _shape = local ?? text.Shape;
    private readonly Dictionary<double, float[]> _frequencies = [];
    private const string Prefix = GatedDecoderGeometry.Language;

    internal Tensor NormalizeEmbedding(Tensor input) => DecoderBlock.Normalize(input, null, _shape.Epsilon);

    internal Tensor FinalNorm(Tensor hidden) =>
        DecoderBlock.Normalize(hidden, weights[Prefix + "norm.weight"], _shape.Epsilon);

    internal Tensor Scores(Tensor final, CancellationToken ct) =>
        ScoreCap.Apply(weights.Project(final, "lm_head", ct), OutputScale);

    internal (double Multiplier, double Cap) OutputScale => (text.OutputMultiplier, text.FinalLogitSoftcapping);

    internal Tensor Transform(Tensor input, LayerRange layers, int position, LayerCache[]? cache, CancellationToken ct,
        int[]? lengths = null)
    {
        using var scope = NewDisposeScope();
        int count = checked((int)input.size(0));
        var tables = new Dictionary<(double Theta, int Window), RotaryTable>();
        RotaryTable? full = null, sliding = null;
        var hidden = input;
        for (int i = layers.Start; i < layers.End; i++)
        {
            ct.ThrowIfCancellationRequested();
            double theta = text.LayerRopeTheta[i];
            int window = _shape.WindowFor(i);
            if (!tables.TryGetValue((theta, window), out var table))
            {
                table = Rotation(theta, window, input, position, count, cache?[i - layers.Start],
                    lengths, window == 0 ? full : sliding);
                if (window == 0) full ??= table;
                else sliding ??= table;
                tables.Add((theta, window), table);
            }
            var next = Block(hidden, i, table, cache?[i - layers.Start], position, count, ct);
            if (i > layers.Start) hidden.Dispose();
            hidden = next;
        }
        return hidden.MoveToOuterDisposeScope();
    }

    private RotaryTable Rotation(double theta, int window, Tensor input, int position, int count,
        LayerCache? cache, int[]? lengths = null, RotaryTable? mask = null)
    {
        if (!_frequencies.TryGetValue(theta, out var frequencies))
            _frequencies.Add(theta, frequencies = theta == 0 ? [] :
                RotaryTable.Frequencies(_shape with { Theta = theta }));
        // RoPE frequencies change the angles, never the causal mask.
        return new(frequencies, input, position, count, lengths, window,
            cachedPrefix: window == 0 ? position : Math.Min(window - 1, position),
            sharedMask: mask, paged: cache?.Pages != null);
    }

    private static string Root(int layer) => FormattableString.Invariant($"{Prefix}layers.{layer}.");

    internal Tensor AttentionPart(Tensor input, int layer, LayerCache? cache, int position, int count, CancellationToken ct,
        int[]? lengths = null)
    {
        double theta = text.LayerRopeTheta[layer];
        var table = Rotation(theta, _shape.WindowFor(layer), input, position, count, cache, lengths);
        return Attention(input, Root(layer), table, cache, position, count, theta != 0, ct, partial: true);
    }

    internal Tensor AddResidual(Tensor contribution, Tensor residual, int layer, bool attention) =>
        Centered(contribution, Root(layer) + (attention ? "post_attention_layernorm" : "post_feedforward_layernorm"),
            text.PostNormEps).add_(residual);

    private Tensor Block(Tensor input, int i, RotaryTable table, LayerCache? cache, int position, int count,
        CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        string root = Root(i);
        var residual = Attention(input, root, table, cache, position, count, text.LayerRopeTheta[i] != 0, ct);
        var down = FeedForward(residual, root, ct);
        return Centered(down, root + "post_feedforward_layernorm", text.PostNormEps)
            .add_(residual).MoveToOuterDisposeScope();
    }

    internal Tensor FeedForwardPart(Tensor input, int layer, CancellationToken ct) => FeedForward(input, Root(layer), ct);

    private Tensor FeedForward(Tensor residual, string root, CancellationToken ct)
    {
        var normalized = Centered(residual, root + "pre_feedforward_layernorm", _shape.Epsilon);
        var (gate, up) = weights.Pair(normalized, root + "mlp.gate_proj", root + "mlp.up_proj", ct);
        var activations = gate.requires_grad ? nn.functional.silu(gate) * up : gate.silu_().mul_(up);
        return weights.Project(activations, root + "mlp.down_proj", ct);
    }

    private Tensor Attention(Tensor input, string root, RotaryTable table, LayerCache? cache, int position, int count,
        bool rotate, CancellationToken ct, bool partial = false)
    {
        using var scope = NewDisposeScope();
        string name = root + "self_attn.";
        var x = Centered(input, root + "input_layernorm", _shape.Epsilon);
        var (query, key, value) = weights.Triple(x, name + "q_proj", name + "k_proj", name + "v_proj", ct);
        Tensor Heads(Tensor values, int heads) => values.view(count, heads, _shape.HeadWidth).transpose(0, 1);
        var q = DecoderBlock.Normalize(Heads(query, _shape.Heads), null, _shape.Epsilon).mul_(text.QkScaleFactor);
        var k = DecoderBlock.Normalize(Heads(key, _shape.KeyValueHeads), null, _shape.Epsilon);
        var v = Heads(value, _shape.KeyValueHeads);
        if (rotate) (q, k) = (table.Rotate(q), table.Rotate(k));
        var combined = DecoderBlock.Grouped(q, k, v, table, _shape, cache, position, count, ct);
        var gate = weights.Project(x, name + "gate_proj", ct).sigmoid_();
        var output = weights.Project(combined.requires_grad ? combined * gate : combined.mul_(gate), name + "o_proj", ct);
        if (partial) return output.MoveToOuterDisposeScope();
        return Centered(output, root + "post_attention_layernorm", text.PostNormEps)
            .add_(input).MoveToOuterDisposeScope();
    }

    private Tensor Centered(Tensor input, string name, double epsilon) =>
        DecoderBlock.Normalize(input, weights[name + ".weight"] + 1, epsilon);
}
