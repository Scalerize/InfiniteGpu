using System.Buffers.Binary;
using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed partial class TensorRegion
{
    // One Unique node has up to four projections. Never duplicate it or split its outputs across devices.
    public bool SharesSelection(int step) => step > 0 && step < Steps.Length &&
        Steps[step].Operation is DataSelection current &&
        Steps[step - 1].Operation is DataSelection previous && current.Follows(previous) &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    internal ImmutableArray<byte[]> RunChecked(ICompiledRegion compiled, IReadOnlyList<byte[]> inputs,
        CancellationToken ct, out ImmutableArray<ImmutableArray<long>> dimensions)
    {
        dimensions = [];
        var tensors = HasVariableOutputs
            ? compiled.RunWithDimensions(inputs, ct, out dimensions)
            : compiled.Run(inputs, ct);
        ct.ThrowIfCancellationRequested();
        ValidateOutputs(inputs, tensors, dimensions);
        return tensors;
    }

    /// <summary>Validate every output and all correlated extents against the invocation's inputs.</summary>
    public void ValidateOutputs(IReadOnlyList<byte[]> inputs, ImmutableArray<byte[]> tensors,
        ImmutableArray<ImmutableArray<long>> dimensions)
    {
        if (tensors.IsDefault || tensors.Length != Outputs.Length ||
            HasVariableOutputs && (dimensions.IsDefault || dimensions.Length != Outputs.Length))
            throw new InvalidDataException("Output count or shape metadata mismatch.");
        Dictionary<int, long>? lengths = null;
        for (int i = 0; i < tensors.Length; ++i)
        {
            int id = Outputs[i];
            var spec = Values[id];
            if (HasVariableOutputs && dimensions[i].IsDefault)
                throw new InvalidDataException("Missing output dimensions.");
            int bytes = HasVariableOutputs ? spec.CheckedBytes(spec.Type, dimensions[i].AsSpan()) : spec.Bytes;
            if (tensors[i] == null || tensors[i].Length != bytes)
                throw new InvalidDataException("Output extent mismatch.");
            if (spec.VariableAxis is not int axis) continue;

            long selected = dimensions[i][axis];
            int step = id - InputCount;
            var selection = (DataSelection)Steps[step].Operation;
            if (selection.Kind == OperationKind.Unique || selection.View == SelectionView.CoordinateColumn)
            {
                while (SharesSelection(step)) --step;
                lengths ??= [];
                if (selected == 0 && selection.Kind == OperationKind.Unique ||
                    !lengths.TryAdd(step, selected) && lengths[step] != selected)
                    throw new InvalidDataException("Selection projections disagree on cardinality.");
            }
            if (selection.Kind == OperationKind.NonMaxSuppression &&
                selection.Parameters.HasFlag(DetectionInputs.Limit))
            {
                var ports = Steps[step].Inputs;
                var scores = Values[ports[1]].Dimensions;
                long limit = BinaryPrimitives.ReadInt64LittleEndian(inputs[ports[2]]);
                if (selected > SelectionLimits.Detections(scores[0], scores[1], scores[2], limit).Count)
                    throw new InvalidDataException("Detection count exceeds the current call's limit.");
            }
        }
    }
}
