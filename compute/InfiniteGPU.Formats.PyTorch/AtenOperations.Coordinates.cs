using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsCoordinateList(LibrarySchema schema) =>
        schema.Name is "index" or "_unsafe_index" or "index_put" or "_unsafe_index_put" or
            "index_put_" or "_index_put_impl" or "_index_put_impl_" &&
        schema.Inputs is [{ Type: "Tensor" }, { Name: "indices", List: true,
            Type: "List[Tensor]" or "List[Optional[Tensor]]" }, ..];

    private static bool CompatibleIndexTwin(LibrarySchema pure, LibrarySchema mutation)
    {
        // This one overload narrows the allowed index element type. In both paths
        // the FX reader accepts tensor-only lists and rejects every None element.
        if (mutation is not { Name: "_index_put_impl_", Overload: "hacked_twin", Inputs.Length: 3 } ||
            pure is not { Name: "_index_put_impl", Overload: "", Inputs.Length: 3 } ||
            mutation.Inputs[1] is not { Type: "List[Tensor]", List: true }) return false;
        return pure.Inputs[1] == mutation.Inputs[1] with { Type = "List[Optional[Tensor]]" } &&
            pure.Inputs[2] == mutation.Inputs[2];
    }

    private static AtenBinding BindCoordinates(OperationKind kind, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments)
    {
        int columns = inputs.Count - (kind == OperationKind.GatherND ? 1 : 2);
        // Even the ATen internal unsafe overloads receive a complete coordinate
        // bounds check in TensorRegion before local execution or delegation.
        var reduction = arguments.Flag("accumulate") ? ScatterReduction.Add : ScatterReduction.None;
        var operation = IndexedOperation.Columns(kind, columns, reduction);
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));
    }
}
