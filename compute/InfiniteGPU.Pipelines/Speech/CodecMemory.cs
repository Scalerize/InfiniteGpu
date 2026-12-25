using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Retain the two states of this recurrent layer only. Gates are projected a tile at a time.</summary>
internal sealed class CodecMemory(CodecLayer step)
{
    private readonly Tensor _hidden = zeros(1, step.Width);
    private readonly Tensor _cell = zeros(1, step.Width);
    private readonly string _suffix = "_l" + step.RecurrentIndex;

    internal Tensor Transform(StageContext stage, Tensor x, bool reset)
    {
        using var scope = NewDisposeScope();
        if (reset)
        {
            _hidden.zero_();
            _cell.zero_();
        }
        var weights = stage.Weights;
        var rows = x.squeeze(0).transpose(0, 1);
        var gates = weights.Linear(rows, weights[step.Path + "weight_ih" + _suffix],
            weights.Optional(step.Path + "bias_ih" + _suffix));
        var result = empty(rows.shape, dtype: rows.dtype);
        for (long i = 0; i < rows.size(0); i++)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scopeRow = NewDisposeScope();
            RecurrentCell.Advance(weights, step.Path, _suffix, gates.narrow(0, i, 1), _hidden, _cell);
            result.narrow(0, i, 1).copy_(_hidden);
        }
        // Keep the following GEMM's strides identical whether this layer crosses an IGPA boundary or not.
        return result.transpose(0, 1).unsqueeze(0).contiguous().MoveToOuterDisposeScope();
    }
}
