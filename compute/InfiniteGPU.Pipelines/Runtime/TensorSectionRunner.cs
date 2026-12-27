using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>One offline lease computes a set of heads or intermediate channels. The original
/// residual and optional metadata stay in order. Only an unfinished reduction needs an extra
/// width-sized tensor. Expanded FFN activations and attention scores never leave the worker.</summary>
internal static class TensorSectionRunner
{
    internal static TensorSection Validate(StageContext stage, int layers, int width, int positions, int heads,
        int expansion, bool pairedAttention = false)
    {
        var part = stage.Section?.Operator(pairedAttention) ?? throw new InvalidDataException("Missing tensor section.");
        if (stage.First || stage.Last || stage.Start < 1 || stage.Start > layers || stage.End != stage.Start + 1 ||
            width <= 0 || positions <= 0 || part.Total != (part.Attention ? heads : expansion) ||
            part.First < 0 || part.Count <= 0 || part.First > part.Total - part.Count)
            throw new InvalidDataException("Tensor section does not match the model.");
        return part;
    }

    internal static PipelineReply Run(StageContext stage, int layers, int width, int positions, int heads,
        int expansion, Func<Tensor, Tensor> project, Func<Tensor, Tensor, Tensor> merge,
        ActivationLimit[]? metadata = null, Action<Tensor[]>? validate = null, Action<Tensor[]>? finish = null,
        int hiddenIndex = 0, bool retainInput = false, int batches = 1, bool singleFrame = false,
        bool pairedAttention = false, Func<Tensor, Tensor>? terminal = null)
    {
        var part = Validate(stage, layers, width, positions, heads, expansion, pairedAttention);
        if (batches < 1 || (uint)hiddenIndex > (metadata?.Length ?? 0) || retainInput && !(part.Starts && part.Attention))
            throw new InvalidDataException("Tensor section does not match the model.");
        var bound = ActivationLimit.Floats(3, checked((long)batches * positions), width);
        int fields = 1 + (metadata?.Length ?? 0);
        var limits = new ActivationLimit[fields + (part.Starts ? 0 : 1)];
        metadata.AsSpan(0, hiddenIndex).CopyTo(limits);
        limits[hiddenIndex] = bound;
        metadata.AsSpan(hiddenIndex).CopyTo(limits.AsSpan(hiddenIndex + 1));
        int outputFields = fields + (retainInput ? 1 : 0);
        if (!part.Starts) limits[^1] = bound;
        using var input = new ActivationStream(stage, false);
        using var output = new ActivationStream(stage, true);
        bool any = false;
        while (!input.End)
        {
            if (any && singleFrame) throw new InvalidDataException("Unexpected additional tensor section frame.");
            any = true;
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var frame = input.ReadBounded(limits);
            var hidden = frame[hiddenIndex];
            if (hidden.shape is not [var batch, var rows, var columns] || batch != batches || columns != width || rows > positions)
                throw new InvalidDataException("Unexpected tensor section activation.");
            using (NewDisposeScope()) validate?.Invoke(frame);
            // A feature pyramid may request the pre-attention state. Append it
            // once, before the first reduction, in the ordinary level order.
            if (retainInput)
            {
                Array.Resize(ref frame, outputFields);
                frame[^1] = hidden;
            }
            var update = Apply(stage, part, hidden, part.Starts ? null : frame[^1], project, merge);
            if (part.Ends)
            {
                frame[hiddenIndex] = update;
                finish?.Invoke(frame);
                if (terminal == null) output.Write(frame.AsSpan(0, outputFields));
                else output.Write(terminal(update));
            }
            else
            {
                if (part.Starts) Array.Resize(ref frame, outputFields + 1);
                frame[^1] = update;
                output.Write(frame);
            }
        }
        if (!any) throw new InvalidDataException("Empty tensor section.");
        return new(Format: "igpa");
    }

    // Both the FFN and the reduction are row-local. A guided diffusion prompt
    // calls this once per branch, preserving different positive/negative lengths.
    internal static Tensor Apply(StageContext stage, TensorSection part, Tensor hidden, Tensor? sum,
        Func<Tensor, Tensor> project, Func<Tensor, Tensor, Tensor> merge)
    {
        if (part.Starts != (sum is null) || sum is not null && !sum.shape.AsSpan().SequenceEqual(hidden.shape))
            throw new InvalidDataException("Unexpected tensor section accumulator.");
        return part.Attention ? Reduce(hidden, 0) :
            Neural.TransformRows(hidden, stage.Limits.PrefillChunkTokens, stage.Cancellation, Reduce);

        Tensor Reduce(Tensor inputRows, long start)
        {
            using var tile = NewDisposeScope();
            var contribution = project(inputRows);
            if (!contribution.shape.AsSpan().SequenceEqual(inputRows.shape))
                throw new InvalidDataException("A tensor contribution changed the residual dimensions.");
            if (sum is not null) contribution.add_(sum.narrow(1, start, inputRows.size(1)));
            return (part.Ends ? merge(inputRows, contribution) : contribution).MoveToOuterDisposeScope();
        }
    }
}
