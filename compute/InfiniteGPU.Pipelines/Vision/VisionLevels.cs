using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Level zero is the embedding. Level n is the output of the first n blocks.
/// Only earlier selections and the current hidden state cross each process boundary.</summary>
internal sealed class VisionLevels(StageContext stage, VisionConfiguration config, bool sequential)
{
    private readonly string _root = config.AxialImage?.Root ?? "backbone.";
    private readonly string _stack = config.AxialImage?.Stack ?? "backbone.encoder.layer.";
    private readonly int[] _levels = config.OutIndices;
    private readonly List<Tensor> _retained = new(config.OutIndices.Length);

    private VisionTransformer Bind(ModelWeights? weights) =>
        new(weights == null ? stage : stage with { Weights = weights }, config, _root);

    internal Tensor Embed(Tensor pixels)
    {
        using var section = sequential ? stage.Weights.Section(_root + "embeddings.") : null;
        return Bind(section).Embed(pixels);
    }

    // Keep a single copy of the normalization and reconstruction parameters for all
    // requested output levels. No encoder layer needs them before this point.
    internal ModelWeights? Head()
    {
        if (!sequential) return null;
        string stem = _root + "embeddings.";
        return stage.Weights.Section(name => !name.StartsWith(_stack, StringComparison.Ordinal) &&
            !name.StartsWith(stem, StringComparison.Ordinal));
    }

    internal (Tensor Auxiliary, Tensor Hidden) Resume(long tokens, ActivationLimit auxiliary)
    {
        int previous = _levels.Count(i => i < stage.Start - 1);
        var limits = new ActivationLimit[checked(2 + previous)];
        limits[0] = auxiliary;
        limits.AsSpan(1).Fill(ActivationLimit.Floats(3, tokens, config.HiddenSize));
        using var input = new ActivationStream(stage, false);
        var frame = input.ReadBounded(limits);
        input.ExpectEnd();
        _retained.AddRange(frame.AsSpan(2));
        return (frame[0], frame[1]);
    }

    internal List<Tensor>? Encode(Tensor auxiliary, Tensor state, int patches, bool gather)
    {
        bool Valid(Tensor map) => map.dtype == ScalarType.Float32 &&
            map.shape.AsSpan().SequenceEqual([1L, patches + 1L + config.NumRegisterTokens, config.HiddenSize]);
        if (!Valid(state) || !_retained.All(Valid)) throw new InvalidDataException("Incompatible image features.");

        int first = Math.Max(0, stage.Start - 1);
        AxialRotation? rotation = first < config.NumHiddenLayers && stage.Runs(first + 1) && config.AxialImage is { Rotary: true } axial
            ? new(axial.Channels / axial.Heads, axial.Theta, 1, axial.Rows, axial.Columns, state, normalizedCenters: true)
            : null;
        for (int i = first; i < config.NumHiddenLayers && stage.Runs(i + 1); ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var section = sequential ? stage.Weights.Section($"{_stack}{i}.") : null;
            var next = Bind(section).Block(state, i, rotation);
            if (_retained.Count < _levels.Length && _levels[_retained.Count] == i) _retained.Add(state);
            else state.Dispose();
            state = next;
        }
        if (!gather)
        {
            using var output = new ActivationStream(stage, true);
            output.Write([auxiliary, state, .. _retained]);
            return null;
        }
        if (_levels is not [] && _levels[^1] == config.NumHiddenLayers) _retained.Add(state);
        else state.Dispose();
        if (_retained.Count != _levels.Length) throw new InvalidDataException("Incomplete image features.");
        return _retained;
    }
}
