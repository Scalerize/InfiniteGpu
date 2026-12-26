using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>One contiguous decoder stage. Source projections are independent of target tokens
/// and stay with the assigned layers. Both histories may share the same bounded paging workspace.</summary>
internal sealed partial class ConditionalDecoder(StageDefinition stage, StageWeights weights, AdaptiveMatrix? optimizer,
    IFrozenLinearDevice? device)
{
    private readonly TransformerShape _shape = weights.LocalShape;
    private readonly CrossAttentionGeometry _layout = stage.Config.CrossAttention!;
    private readonly SequenceBlock _block = new(stage.Config.CrossAttention!.PreNorm, stage.Config.RmsNormEps,
        stage.Config.HiddenAct);
    private readonly string[] _roots = Enumerable.Range(stage.Layers.Start, stage.Layers.Count)
        .Select(stage.Config.CrossAttention!.Layer).ToArray();

    private readonly struct Projections(ConditionalDecoder owner, CancellationToken ct) : ISequenceWeights
    {
        public Tensor Linear(Tensor input, string prefix) => owner.Project(input, prefix, ct);
        public (Tensor, Tensor) Pair(Tensor input, string first, string second) => owner.Pair(input, first, second, ct);
        public Tensor Norm(Tensor input, string prefix, double epsilon) => owner.Norm(input, prefix, epsilon);
    }

    private Tensor Project(Tensor x, string name, CancellationToken ct) =>
        weights.Projection(name + ".weight").Project(x, weights.Optional(name + ".bias"), ct, optimizer, device);

    private (Tensor, Tensor) Pair(Tensor x, string first, string second, CancellationToken ct)
    {
        var group = device == null ? weights.ProjectGroup(x, first, second, null, ct) : null;
        return group == null ? (Project(x, first, ct), Project(x, second, ct)) : (group[0], group[1]);
    }

    private (Tensor, Tensor, Tensor) Triple(Tensor x, string query, string key, string value, CancellationToken ct)
    {
        var group = device == null ? weights.ProjectGroup(x, query, key, value, ct) : null;
        return group == null ? (Project(x, query, ct), Project(x, key, ct), Project(x, value, ct))
            : (group[0], group[1], group[2]);
    }

    private Tensor Norm(Tensor input, string name, double epsilon) =>
        nn.functional.layer_norm(input, [(long)_shape.Width], weights[name + ".weight"], weights.Optional(name + ".bias"), epsilon);

    internal Tensor FinalNorm(Tensor x) => _layout.Relative is { } relative ? RelativeOutput(x, relative) :
        _layout.FinalNorm ? Norm(x, _layout.Root + "layer_norm", _shape.Epsilon) : x;

    private Tensor Heads(Tensor x) => x.view(-1, _shape.Heads, _shape.HeadWidth).transpose(0, 1);

    internal void Store(Tensor source, int count, SequenceState state, CancellationToken ct)
    {
        for (int i = 0; i < _roots.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            bool relative = _layout.Relative != null;
            string path = _roots[i] + (relative ? "layer.1.EncDecAttention." : "encoder_attn.");
            var (k, v) = Pair(source, path + (relative ? "k" : "k_proj"), path + (relative ? "v" : "v_proj"), ct);
            state.Encoder![i].StoreSource(Heads(k), Heads(v), state.SourceRows, count, ct);
        }
        state.SourceRows += count;
    }

    internal Tensor Embed(Tensor input, int offset, CancellationToken ct)
    {
        if (_layout.Relative != null) return input;
        var hidden = _layout.ScaleEmbedding ? input.mul(Math.Sqrt(_shape.Width)) : input;
        hidden = _layout.Sinusoidal ? SinusoidalPositions.Add(hidden, offset) :
            weights.AddPositions(hidden, _layout.Root + "embed_positions.weight", checked(offset + _layout.PositionOffset), ct);
        return _layout.EmbeddingNorm ? Norm(hidden, _layout.Root + "layernorm_embedding", _shape.Epsilon) : hidden;
    }

    internal Tensor Transform(Tensor input, int count, int offset, SequenceState state, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var hidden = stage.First ? Embed(input, offset, ct) : input;
        bool paged = state.Cache[0].Pages != null;
        var mask = _layout.Relative == null ? new RotaryTable([], input, offset, count, paged: paged) : null;
        var shared = !paged && _layout.SharedTable is { } table
            ? Bias(table, 0, offset + count, offset, count, false) : null;
        for (int i = 0; i < _roots.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            var attended = Step(hidden, DecoderOp.TensorAttention);
            var conditioned = Step(attended, DecoderOp.TensorCrossAttention);
            var next = Step(conditioned, DecoderOp.TensorFeedForward);
            if (i > 0) hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();

            Tensor Step(Tensor residual, DecoderOp phase)
            {
                var update = Part(residual, i, phase, state, offset, count, ct, mask, shared);
                return AddResidual(update, residual, i, phase, ct);
            }
        }
        return hidden.MoveToOuterDisposeScope();
    }

    internal Tensor Part(Tensor residual, int layer, DecoderOp phase, SequenceState state, int offset, int count,
        CancellationToken ct, RotaryTable? mask = null, Tensor? shared = null)
    {
        using var scope = NewDisposeScope();
        if (_layout.Relative != null)
            return RelativePart(residual, layer, phase, state, offset, count, shared, ct).MoveToOuterDisposeScope();

        string root = _roots[layer];
        var projections = new Projections(this, ct);
        if (phase == DecoderOp.TensorFeedForward)
            return _block.Project(projections, residual, root).MoveToOuterDisposeScope();
        bool self = phase == DecoderOp.TensorAttention;
        string path = root + (self ? "self_attn" : "encoder_attn");
        var x = _block.Input(projections, residual, path + "_layer_norm");
        Tensor y;
        if (self)
        {
            var cache = state.Cache[layer];
            mask ??= new RotaryTable([], x, offset, count, paged: cache.Pages != null);
            var (q, k, v) = Triple(x, path + ".q_proj", path + ".k_proj", path + ".v_proj", ct);
            y = DecoderBlock.Grouped(Heads(q), Heads(k), Heads(v), mask, _shape, cache, offset, count, ct);
        }
        else y = state.Encoder![layer].ReadSource(Heads(Project(x, path + ".q_proj", ct)), count, state.SourceRows, ct);
        return Project(y, path + ".out_proj", ct).MoveToOuterDisposeScope();
    }

    internal Tensor AddResidual(Tensor contribution, Tensor residual, int layer, DecoderOp phase, CancellationToken ct)
    {
        if (_layout.Relative != null || _block.PreNorm) return residual + contribution;
        string norm = phase switch
        {
            DecoderOp.TensorAttention => "self_attn_layer_norm",
            DecoderOp.TensorCrossAttention => "encoder_attn_layer_norm",
            DecoderOp.TensorFeedForward => "final_layer_norm",
            _ => throw new InvalidDataException("Unexpected decoder reduction.")
        };
        return _block.Residual(new Projections(this, ct), residual, contribution, _roots[layer] + norm);
    }
}
