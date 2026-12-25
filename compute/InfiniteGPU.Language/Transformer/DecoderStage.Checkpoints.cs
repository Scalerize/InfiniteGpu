using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

public sealed partial class DecoderStage
{
    private readonly int _groupLayers;

    private Frame ForwardFrame(Tensor input, int tokens, int[]? lengths, LookupBatch lookups, CancellationToken ct)
    {
        if (_groupLayers == Definition.Layers.Count)
            return new(Definition.First ? null : input, Transform(input, tokens, 0, null, ct, lengths, lookups: lookups), tokens);

        // A request owns its packing descriptor only until the reply. Replay must see
        // the same independent sequences even if the caller reuses the array.
        int[]? segments = lengths == null ? null : [.. lengths];
        var boundaries = new Tensor?[(Definition.Layers.Count - 1) / _groupLayers];
        var hidden = input;
        for (int i = 0; i < boundaries.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            // Use training kernels here too. The graph dies with this scope, leaving
            // just a detached input for the next group. No inference cache is created.
            var output = Transform(hidden, tokens, 0, null, ct, segments, Group(i, boundaries.Length), lookups: lookups);
            hidden = output.detach().requires_grad_(true).MoveToOuterDisposeScope();
            boundaries[i] = hidden;
        }
        var final = Transform(hidden, tokens, 0, null, ct, segments, Group(boundaries.Length, boundaries.Length), lookups: lookups);
        return new(input, final, tokens, boundaries, segments, lookups.Keep());
    }

    private void Replay(Frame frame, CancellationToken ct)
    {
        if (frame.Boundaries is not { } boundaries) return;
        // The loss or incoming derivative already consumed the final group's graph.
        // Each earlier group accumulates its adapter gradients exactly once.
        for (int i = boundaries.Length - 1; i >= 0; --i)
        {
            ct.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var boundary = boundaries[i]!;
            using var gradient = boundary.grad ?? throw new InvalidOperationException("Missing layer boundary gradient.");
            var input = i == 0 ? frame.Input! : boundaries[i - 1]!;
            var output = Transform(input, frame.Tokens, 0, null, ct, frame.Lengths, Group(i, boundaries.Length), lookups: frame.Lookups);
            output.backward([gradient]);
            ct.ThrowIfCancellationRequested();
            _weights.Gradient?.Check();
            boundary.Dispose();
            boundaries[i] = null;
        }
    }

    // Align from the end so the last group, which is not recomputed, is always full.
    private LayerRange Group(int index, int boundaries)
    {
        int end = Definition.Layers.End - (boundaries - index) * _groupLayers;
        int start = index == 0 ? Definition.Layers.Start : end - _groupLayers;
        return new(start, end - start);
    }
}
