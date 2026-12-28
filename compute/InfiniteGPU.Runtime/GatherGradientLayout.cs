using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Validate the adjoint against the exact output shape of the corresponding gather.</summary>
public sealed class GatherGradientLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public GatherGradientLayout(GatherAdjoint op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length)) throw new InvalidDataException("Invalid lookup derivative arity.");
        bool elements = op.Kind == OperationKind.GatherElementsGradient;
        Output = elements ? inputs[1] : new(ScalarType.Float32, op.SourceShape.AsSpan());
        var index = inputs[op.Indices];
        var update = inputs[0];
        var forward = new GatherOperation(elements ? OperationKind.GatherElements : OperationKind.Gather, op.Axis);
        if (!RegionShapes.Infer(forward, [Output, index]).Matches(update) ||
            !elements && !op.Embedding && index.Dimensions.Length != 1)
            throw new InvalidDataException("Lookup gradient dimensions do not match the forward result.");

        long slots = index.Bytes / sizeof(long);
        long cells = update.Bytes / sizeof(float);
        int rank = Output.Dimensions.Length;
        // The zero destination cannot alias the supplied gradient or the primal.
        Workspace = (long)Output.Bytes + rank * sizeof(long);
        Work = Output.Bytes / sizeof(float) + cells + slots;
        if (elements) return;
        if (!op.Embedding)
        {
            if (cells > int.MaxValue / sizeof(long))
                throw new InvalidDataException("Expanded selection indices exceed the tensor budget.");
            Workspace += 2L * rank * sizeof(long) + index.Bytes + cells * sizeof(long);
            Work += cells;
            return;
        }

        Workspace += sizeof(long) + (long)index.Bytes; // unsqueezed coordinate tuples
        if (op.ScaleByFrequency)
        {
            // Count in FP32 only while every possible multiplicity is an exact integer.
            if (slots > (1 << 24)) throw new NotSupportedException("Inexact embedding frequency.");
            long rows = Output.Dimensions[0];
            Workspace += sizeof(long) * (1L + index.Dimensions.Length) + sizeof(float) *
                (2 * rows + 4 * slots + cells + 1);
            Work += rows + 4 * slots + cells;
        }
        if (op.PaddingIndex >= 0)
        {
            Workspace += sizeof(long) + sizeof(float) + 2 * slots + update.Bytes;
            Work += slots + cells;
        }
    }
}
