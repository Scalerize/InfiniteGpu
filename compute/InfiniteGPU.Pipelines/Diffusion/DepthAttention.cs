using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>Attend over completed residual groups and the current partial
/// group. Materialize only the scalar logits of the depth axis.</summary>
internal sealed class DepthAttention(ModelWeights weights)
{
    private readonly List<Tensor> _groups = [];
    private Tensor? _partial;

    internal void Start(Tensor input) => _groups.Add(input);

    internal void Add(Tensor delta)
    {
        if (_partial is null) _partial = delta.MoveToOuterDisposeScope();
        else _partial.add_(delta);
    }

    internal void Complete()
    {
        if (_partial is null) return;
        _groups.Add(_partial);
        _partial = null;
    }

    internal Tensor Read(string projection)
    {
        using var scope = NewDisposeScope();
        int count = _groups.Count + (_partial is null ? 0 : 1);
        if (count == 1) return _groups[0].alias().MoveToOuterDisposeScope();
        Tensor Value(int index) => index < _groups.Count ? _groups[index] : _partial!;
        var logits = new Tensor[count];
        for (int i = 0; i < count; ++i)
        {
            using var keys = DecoderBlock.Normalize(Value(i), null, 1e-6);
            logits[i] = weights.Linear(keys, "video.attn_res." + projection);
        }
        var probabilities = cat(logits, -1).softmax(-1);
        var result = Value(0).mul(probabilities.narrow(-1, 0, 1));
        for (int i = 1; i < count; ++i)
        {
            using var term = Value(i).mul(probabilities.narrow(-1, i, 1));
            result.add_(term);
        }
        return result.MoveToOuterDisposeScope();
    }
}
