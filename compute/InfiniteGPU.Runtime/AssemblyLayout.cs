using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>FP32 sequence geometry. Accounts for all reshape outputs and Int64 shape initializers.</summary>
public sealed class AssemblyLayout
{
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public AssemblyLayout(PortableOperation operation, TensorSpec[] inputs)
    {
        if (!operation.Accepts(inputs.Length) || inputs.Any(x => x.Type != ScalarType.Float32))
            throw Invalid();
        long data = inputs.Sum(x => (long)x.Bytes);
        int n = inputs.Length;
        switch (operation)
        {
            case FlatSection section:
                if (inputs[0].Dimensions is not [var available] || section.End > available) throw Invalid();
                Output = new(ScalarType.Float32, section.Shape.AsSpan());
                Workspace = Output.Bytes + (2 + Math.Max(1, section.Shape.Length)) * sizeof(long);
                Work = 2L * Output.Bytes / sizeof(float);
                break;
            case CombinationRows combinations:
                if (inputs[0].Dimensions is not [var length]) throw Invalid();
                Output = new(ScalarType.Float32, [combinations.Count(length), combinations.Width]);
                Workspace = (long)Output.Bytes / sizeof(float) * sizeof(long);
                Work = 3L * Output.Bytes / sizeof(float);
                break;
            case MeshCoordinate mesh:
                if (inputs[0].Dimensions.Length > 1 || mesh.Shape[mesh.Axis] != data / sizeof(float)) throw Invalid();
                Output = new(ScalarType.Float32, mesh.Shape.AsSpan());
                Workspace = data + 2 * mesh.Shape.Length * sizeof(long);
                Work = (data + Output.Bytes) / sizeof(float);
                break;
            case ChunkConcatenation chunks:
                int rank = inputs[0].Dimensions.Length;
                if (rank == 0 || chunks.Axis < -rank || chunks.Axis >= rank) throw Invalid();
                int axis = (int)(chunks.Axis < 0 ? chunks.Axis + rank : chunks.Axis);
                if (axis > 6) throw Invalid();
                long total = 0;
                foreach (var value in inputs)
                {
                    if (value.Dimensions.Length != rank ||
                        !value.Dimensions.AsSpan()[..axis].SequenceEqual(inputs[0].Dimensions.AsSpan()[..axis]))
                        throw Invalid();
                    total += ChunkWidth(value, axis, chunks.Chunks);
                }
                Output = new(ScalarType.Float32, [.. inputs[0].Dimensions.AsSpan()[..axis], chunks.Chunks, total]);
                Workspace = 2L * Output.Bytes + (2 * rank + axis + 2) * n * sizeof(long);
                Work = 3L * Output.Bytes / sizeof(float);
                break;
            case SequenceAssembly { Kind: OperationKind.CartesianProduct }:
                long rows = 1;
                foreach (var value in inputs)
                {
                    if (value.Dimensions is not [long extent] || extent > int.MaxValue / rows / n / sizeof(float))
                        throw Invalid();
                    rows *= extent;
                }
                Output = new(ScalarType.Float32, [rows, n]);
                Workspace = data + 2L * Output.Bytes + (n * n + n + 2) * sizeof(long);
                Work = (data + 3L * Output.Bytes) / sizeof(float);
                break;
            case SequenceAssembly { Kind: OperationKind.FlattenDense }:
                Output = new(ScalarType.Float32, [data / sizeof(float)]);
                Workspace = data + sizeof(long);
                Work = 2 * data / sizeof(float);
                break;
            case SequenceAssembly { Kind: OperationKind.BlockDiagonal }:
                long height = 0, width = 0;
                foreach (var value in inputs)
                {
                    var (h, w) = Matrix(value);
                    height += h;
                    width += w;
                }
                Output = new(ScalarType.Float32, [height, width]);
                Workspace = data + Output.Bytes + 6 * n * sizeof(long);
                Work = (data + 2L * Output.Bytes) / sizeof(float);
                break;
            default: throw Invalid();
        }
    }

    public static long ChunkWidth(TensorSpec input, int axis, int parts)
    {
        long length = input.Dimensions[axis];
        long width = (length + parts - 1) / parts;
        for (int i = axis + 1; i < input.Dimensions.Length; ++i) width *= input.Dimensions[i];
        return width;
    }

    public static (long Height, long Width) Matrix(TensorSpec input) => input.Dimensions switch
    {
        [] => (1, 1),
        [long length] => (1, length),
        [long height, long width] => (height, width),
        _ => throw Invalid()
    };

    private static InvalidDataException Invalid() => new("Incompatible tensor sequence.");
}
