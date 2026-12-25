using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>The input gate projections are matrix products over independent timesteps.
/// Only the recurrent contribution and state update are evaluated in sequence order.</summary>
internal sealed class RecurrentVideoTemporal(StageContext stage, RecurrentVideoGeometry model)
{
    internal Tensor Layer(Tensor input, int index)
    {
        using var scope = NewDisposeScope();
        var layer = model.Recurrent[index];
        var output = empty([model.NumFrames, layer.OutputWidth], ScalarType.Float32);
        Direction(input, output, index, layer, false);
        if (layer.Bidirectional) Direction(input, output, index, layer, true);
        return output.MoveToOuterDisposeScope();
    }

    private void Direction(Tensor input, Tensor output, int index, VideoRecurrence layer, bool reverse)
    {
        using var scope = NewDisposeScope();
        var weights = stage.Weights;
        string suffix = $"_l{index}" + (reverse ? "_reverse" : "");
        var matrix = weights[model.Lstm + "weight_ih" + suffix];
        var bias = weights.Optional(model.Lstm + "bias_ih" + suffix);
        var hidden = zeros([1, layer.ProjectionWidth]);
        var cell = zeros([1, layer.HiddenWidth]);
        var destination = output.narrow(1, reverse ? layer.ProjectionWidth : 0, layer.ProjectionWidth);
        int step = Math.Min(stage.Limits.PrefillChunkTokens, model.NumFrames);
        for (int first = 0; first < model.NumFrames; first += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(step, model.NumFrames - first);
            int start = reverse ? model.NumFrames - first - rows : first;
            var gates = weights.Linear(input.narrow(0, start, rows), matrix, bias);
            for (int i = 0; i < rows; ++i)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                int row = reverse ? rows - 1 - i : i;
                using var projected = gates.narrow(0, row, 1);
                RecurrentCell.Advance(weights, model.Lstm, suffix, projected, hidden, cell);
                using var frame = destination.narrow(0, start + row, 1);
                frame.copy_(hidden);
            }
        }
    }

    internal PipelineReply Head(Tensor sequence, Dictionary<int, string>? labels)
    {
        using var scope = NewDisposeScope();
        var last = model.Recurrent[^1];
        var pooled = model.Pooling switch
        {
            TemporalPooling.Mean => sequence.mean([0], keepdim: true),
            TemporalPooling.Max => sequence.max(0, keepdim: true).values,
            TemporalPooling.Hidden when last.Bidirectional => cat([
                sequence.narrow(0, model.NumFrames - 1, 1).narrow(1, 0, last.ProjectionWidth),
                sequence.narrow(0, 0, 1).narrow(1, last.ProjectionWidth, last.ProjectionWidth)
            ], dim: 1),
            _ => sequence.narrow(0, model.NumFrames - 1, 1)
        };
        if (stage.Task == "video-feature-extraction") return PipelineReply.Data(Neural.Floats(pooled));
        if (model.Classifier == null) throw new InvalidDataException("Missing video classifier.");
        var features = model.Activation switch
        {
            ClassifierActivation.Relu => pooled.relu(),
            ClassifierActivation.LeakyRelu => nn.functional.leaky_relu(pooled, model.NegativeSlope),
            ClassifierActivation.Tanh => pooled.tanh(),
            ClassifierActivation.Gelu => pooled.gelu(),
            _ => pooled
        };
        var scores = stage.Weights.Linear(features, model.Classifier).softmax(-1);
        return Classification.Top(Neural.Floats(scores), labels);
    }
}
