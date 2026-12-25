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
    private readonly TransformerShape _shape = stage.Config.Shape;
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

    internal Tensor Transform(Tensor input, int count, int offset, SequenceState state, CancellationToken ct)
    {
        if (_layout.Relative != null) return Relative(input, count, offset, state, ct);
        using var scope = NewDisposeScope();
        var hidden = input;
        if (stage.First)
        {
            if (_layout.ScaleEmbedding) hidden = hidden.mul(Math.Sqrt(_shape.Width));
            hidden = _layout.Sinusoidal ? SinusoidalPositions.Add(hidden, offset) :
                weights.AddPositions(hidden, _layout.Root + "embed_positions.weight", checked(offset + _layout.PositionOffset), ct);
            if (_layout.EmbeddingNorm) hidden = Norm(hidden, _layout.Root + "layernorm_embedding", _shape.Epsilon);
        }
        // Learned positions have already been applied. Only the causal mask is needed here.
        var mask = new RotaryTable([], input, offset, count, paged: stage.Workload.AttentionPageTokens != 0);
        var projections = new Projections(this, ct);
        for (int i = 0; i < _roots.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var layer = NewDisposeScope();
            var attended = Attend(hidden, state.Cache[i], _roots[i] + "self_attn", mask);
            var conditioned = Attend(attended, state.Encoder![i], _roots[i] + "encoder_attn", null);
            var next = _block.FeedForward(projections, conditioned, _roots[i]);
            if (i > 0) hidden.Dispose();
            hidden = next.MoveToOuterDisposeScope();
        }
        return hidden.MoveToOuterDisposeScope();

        Tensor Attend(Tensor residual, LayerCache cache, string path, RotaryTable? causal)
        {
            using var attention = NewDisposeScope();
            string norm = path + "_layer_norm";
            var x = _block.Input(projections, residual, norm);
            Tensor y;
            if (causal == null)
                y = cache.ReadSource(Heads(Project(x, path + ".q_proj", ct)), count, state.SourceRows, ct);
            else
            {
                string query = path + ".q_proj", key = path + ".k_proj", value = path + ".v_proj";
                var (q, k, v) = Triple(x, query, key, value, ct);
                y = DecoderBlock.Grouped(Heads(q), Heads(k), Heads(v), causal, _shape, cache, offset, count, ct);
            }
            return _block.Residual(projections, residual, Project(y, path + ".out_proj", ct), norm)
                .MoveToOuterDisposeScope();
        }
    }
}
