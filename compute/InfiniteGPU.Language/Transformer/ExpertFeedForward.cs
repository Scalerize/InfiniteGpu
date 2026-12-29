using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Top-k sparse gated FFN. Every selected expert processes its assigned tokens as one
/// matrix. Only integer indices leave the device, keeping the route probabilities differentiable.</summary>
internal sealed class ExpertFeedForward
{
    private readonly StageWeights _weights;
    private readonly ExpertGeometry _shape;
    private readonly FrozenMatrix _router, _sharedGate, _sharedUp, _sharedDown, _sharedRouter;
    private readonly Tensor? _correction;
    private readonly ExpertKeys[] _keys;
    private readonly AdaptiveMatrix? _matrix;
    private readonly IFrozenLinearDevice? _device;
    private readonly int[]? _previous;
    private readonly bool _split;
    private int _retained;

    internal ExpertFeedForward(StageWeights weights, ExpertGeometry shape, int layer,
        AdaptiveMatrix? matrix, IFrozenLinearDevice? device, string model = "model.")
    {
        (_weights, _shape, _matrix, _device) = (weights, shape, matrix, device);
        string prefix = shape.Prefix(layer, model);
        if (!weights.TensorFollower)
        {
            _router = weights.Projection(prefix + "gate.weight");
            if (shape.CorrectionBias) _correction = weights[prefix + "gate.e_score_correction_bias"];
        }
        _keys = Enumerable.Range(0, shape.Stacked ? 1 : shape.Count).Select(i => shape.Keys(prefix, i)).ToArray();
        _split = weights.SplitBank(_keys, shape.Count);
        if (!shape.Stacked && weights.ReuseExperts) _previous = new int[shape.Selected];
        if (shape.SharedChannels == 0) return;
        _sharedGate = weights.Projection(prefix + shape.SharedPrefix + "gate_proj.weight");
        _sharedUp = weights.Projection(prefix + shape.SharedPrefix + "up_proj.weight");
        _sharedDown = weights.Projection(prefix + shape.SharedPrefix + "down_proj.weight");
        if (!shape.SharedAdditive) _sharedRouter = weights.Projection(prefix + "shared_expert_gate.weight");
    }

    internal Tensor Forward(Tensor input, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var (scores, chosen) = Decide(input, ct);
        var host = chosen.to(CPU).contiguous();
        return ApplyRoutes(input, scores, MemoryMarshal.Cast<byte, long>(host.bytes), ct).MoveToOuterDisposeScope();
    }

    private (Tensor Scores, Tensor Chosen) Decide(Tensor input, CancellationToken ct)
    {
        var (scores, chosen) = Route(input, ct);
        if (_shape.Normalize) scores = scores / scores.sum(-1, keepdim: true).clamp_min_(1e-20);
        if (_shape.Scale != 1) scores = scores * _shape.Scale;
        return (scores.reshape(-1, 1), chosen);
    }

    internal int[] ExportRoutes(Tensor input, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var (scores, chosen) = Decide(input, ct);
        int slots = checked((int)scores.size(0));
        var routes = new int[checked(2 * slots)];
        chosen.to(ScalarType.Int32, CPU).contiguous().bytes.CopyTo(MemoryMarshal.AsBytes(routes.AsSpan(0, slots)));
        scores.to(CPU).contiguous().bytes.CopyTo(MemoryMarshal.AsBytes(routes.AsSpan(slots)));
        return routes;
    }

    internal Tensor ForwardRouted(Tensor input, int[] routes, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int slots = routes.Length / 2;
        var host = empty(slots, 1, dtype: ScalarType.Float32, device: CPU);
        MemoryMarshal.AsBytes(routes.AsSpan(slots)).CopyTo(host.bytes);
        var ids = GC.AllocateUninitializedArray<long>(slots);
        for (int i = 0; i < slots; i++) ids[i] = routes[i];
        return ApplyRoutes(input, host.to(input.device), ids, ct).MoveToOuterDisposeScope();
    }

    private Tensor ApplyRoutes(Tensor input, Tensor scores, ReadOnlySpan<long> ids, CancellationToken ct)
    {
        var output = zeros_like(input);
        bool single = input.size(0) == 1;
        if (_previous != null) UpdateReaders(single ? ids : []);
        if (single && _split) OrderedSingle(input, scores, ids, output, ct);
        else if (single)
        {
            for (int i = 0; i < ids.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var pass = NewDisposeScope();
                var result = Apply((int)ids[i], input, ct, _previous != null);
                if (!DecodeVectors.TryAccumulate(output, result, scores, i))
                    output.add_((result * scores.narrow(0, i, 1)).to_type(input.dtype));
            }
        }
        else Scatter(input, scores, ids, output, ct);
        if (_sharedGate.Present)
        {
            var common = FeedForward(input, _sharedGate, _sharedUp, _sharedDown, _matrix, ct);
            if (_sharedRouter.Present)
                common = common * _sharedRouter.Project(input, null, ct, _matrix, _device).sigmoid();
            output.add_(common);
        }
        return output;
    }

    private (Tensor Scores, Tensor Chosen) Route(Tensor input, CancellationToken ct)
    {
        var logits = _shape.FloatRouter
            ? _router.ProjectFloat(input, ct, _matrix, _device)
            : _router.Project(input, null, ct, _matrix, _device);
        var scores = _shape.Sigmoid ? logits.to_type(ScalarType.Float32).sigmoid() : logits.softmax(-1, ScalarType.Float32);
        if (_correction is null && _shape.Groups == _shape.SelectedGroups) return scores.topk(_shape.Selected);

        // The load-balancing bias changes destinations only. Mixture coefficients
        // always come from the original probabilities of the selected experts.
        var ranking = _correction is null ? scores : scores + _correction;
        if (_shape.Groups > _shape.SelectedGroups)
        {
            var groups = ranking.view(input.size(0), _shape.Groups, -1);
            var strength = _correction is null ? groups.amax([-1]) : groups.topk(2).values.sum(-1);
            var selected = strength.topk(_shape.SelectedGroups).indexes;
            var keep = zeros_like(strength).scatter_(1, selected, ones_like(selected, dtype: strength.dtype));
            ranking = groups.masked_fill(keep.eq(0).unsqueeze(-1), float.NegativeInfinity).view_as(scores);
        }
        var chosen = ranking.topk(_shape.Selected).indexes;
        return (scores.gather(1, chosen), chosen);
    }

    private void Visit(int expert, CancellationToken ct) =>
        _weights.Visit(_keys[_shape.Stacked ? 0 : expert], _shape.Stacked ? expert : 0, ct);

    // Visit every group without exposing which experts the router selected.
    // The small output buffer preserves the original top-k floating-point sum.
    private void OrderedSingle(Tensor input, Tensor scores, ReadOnlySpan<long> ids, Tensor output, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var ranks = new int[_shape.Count];
        for (int i = 0; i < ids.Length; i++) ranks[ids[i]] = i + 1;
        var values = empty(ids.Length, input.size(-1), dtype: input.dtype, device: input.device);
        for (int expert = 0; expert < _shape.Count; ++expert)
        {
            Visit(expert, ct);
            int rank = ranks[expert] - 1;
            if (rank < 0) continue;
            using var pass = NewDisposeScope();
            var result = Apply(expert, input, ct);
            values.narrow(0, rank, 1).copy_((result * scores.narrow(0, rank, 1)).to_type(input.dtype));
        }
        for (int i = 0; i < ids.Length; i++)
        {
            using var row = values.narrow(0, i, 1);
            output.add_(row);
        }
    }

    private void Scatter(Tensor input, Tensor scores, ReadOnlySpan<long> ids, Tensor output, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        // Counting sort is linear in tokens*k + experts. A one-hot expert mask would
        // instead allocate tokens*k*experts entries and scan it once per expert.
        var starts = new int[_shape.Count + 1];
        foreach (long id in ids) starts[id]++;
        for (int i = 1; i < starts.Length; ++i) starts[i] += starts[i - 1];
        var host = empty(2, ids.Length, dtype: ScalarType.Int64, device: CPU);
        var order = MemoryMarshal.Cast<byte, long>(host.bytes);
        for (int i = ids.Length - 1; i >= 0; --i)
        {
            int slot = --starts[ids[i]];
            order[slot] = i / _shape.Selected;
            order[ids.Length + slot] = i;
        }
        var indices = host.to(input.device);
        var tokens = indices.select(0, 0);
        var selections = indices.select(0, 1);
        for (int expert = 0; expert < _shape.Count; ++expert)
        {
            if (_split) Visit(expert, ct);
            int begin = starts[expert], count = starts[expert + 1] - begin;
            if (count == 0) continue;
            ct.ThrowIfCancellationRequested();
            using var pass = NewDisposeScope();
            var token = tokens.narrow(0, begin, count);
            var weight = scores.index_select(0, selections.narrow(0, begin, count));
            var values = Apply(expert, input.index_select(0, token), ct);
            output.index_add_(0, token, (values * weight).to_type(input.dtype), 1);
        }
    }

    // Calls are serialized by DecoderStage. Evict old routes before opening any new
    // matrix, so even a complete change of top-k stays inside the same reservation.
    private void UpdateReaders(ReadOnlySpan<long> next)
    {
        foreach (int previous in _previous.AsSpan(0, _retained))
            if (!next.Contains(previous)) _weights.Release(_keys[previous]);
        for (int i = 0; i < next.Length; i++) _previous![i] = (int)next[i];
        _retained = next.Length;
    }

    private Tensor Apply(int expert, Tensor input, CancellationToken ct, bool reuse = false)
    {
        using var scope = NewDisposeScope();
        int count = _shape.Stacked ? _shape.Count : 0;
        var keys = _keys[_shape.Stacked ? 0 : expert];
        var gate = _weights.Expert(keys.Gate, expert, count, reuse);
        var up = keys.Up == null ? default : _weights.Expert(keys.Up, expert, count, reuse);
        var down = _weights.Expert(keys.Down, expert, count, reuse);
        // Temporary views of stacked tensors must never be retained in the transform cache.
        return FeedForward(input, gate, up, down, _shape.Stacked ? null : _matrix, ct).MoveToOuterDisposeScope();
    }

    private Tensor FeedForward(Tensor input, FrozenMatrix gate, FrozenMatrix up, FrozenMatrix down,
        AdaptiveMatrix? matrix, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var left = gate.Project(input, null, ct, matrix, _device);
        Tensor right;
        if (up.Present) right = up.Project(input, null, ct, matrix, _device);
        else
        {
            var parts = left.chunk(2, -1);
            (left, right) = (parts[0], parts[1]);
        }
        // SiLU returns fresh storage even when the gate is a view into a stacked projection.
        var activated = Pointwise.Activate(left, _shape.Activation);
        var product = _shape.Activation == "silu" && !is_grad_enabled() && left.is_cpu() &&
            left.dtype == right.dtype && left.ndim == 2 && right.ndim == 2 &&
            left.size(0) == 1 && right.size(0) == 1 && left.size(1) == 512 && right.size(1) == 512
            ? activated.mul_(right) : activated * right;
        return down.Project(product, null, ct, matrix, _device).MoveToOuterDisposeScope();
    }
}
