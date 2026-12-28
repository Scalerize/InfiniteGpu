using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public static bool IsCoordinateTuple(LibrarySchema schema) =>
        schema.Name is "nonzero_numpy" or "where" && schema.Overload == "" && !schema.WritesState &&
        schema.Inputs is [{ Type: "Tensor", Out: false }] &&
        schema.Outputs is [{ Type: "List[Tensor]", List: true, Out: false }];

    private static AtenBinding TerminalSelection(LibrarySchema schema, OperationKind kind,
        IReadOnlyList<TensorSpec> inputs, AtenArguments args, int output)
    {
        var source = inputs[0];
        if (source.Type is not (ScalarType.Float32 or ScalarType.Bool or ScalarType.Int64) ||
            source.Dimensions.IsEmpty || source.VariableAxis.HasValue) throw Unsupported();
        DataSelection selection;
        if (IsStorageReset(schema))
        {
            // ATen discards the old storage and returns a one-dimensional empty
            // tensor. A false mask of length one always selects zero entries.
            if (inputs.Count != 1 || source.Type != ScalarType.Float32 || output != 0) throw Unsupported();
            selection = new(OperationKind.Compress);
            return new(selection, [0, 1], [new(ScalarType.Bool, [0], 1)],
                RegionShapes.Infer(selection, [source, new TensorSpec(ScalarType.Bool, [1])]));
        }
        if (kind == OperationKind.NonZero)
            selection = IsCoordinateTuple(schema) ? DataSelection.Column(output) :
                DataSelection.ForView(kind, SelectionView.CoordinateRows);
        else if (kind == OperationKind.Compress)
            selection = DataSelection.ForView(kind, SelectionView.MaskGrid);
        else
        {
            // The unrequested projections in ATen are empty placeholders.
            // Expose only complete, sorted tuples until those are represented.
            if (args.Get("sorted") is AtenFlag { Value: false } || !args.Flag("return_inverse") ||
                schema.Name != "_unique" && !args.Flag("return_counts")) throw Unsupported();
            int? axis = args.Get("dim") is AtenInteger dim ? checked((int)dim.Value) : null;
            int projection = output == 0 ? 0 : output + 1;
            selection = schema.Name is "unique_consecutive" or "unique_dim_consecutive"
                ? DataSelection.Runs(axis, projection)
                : projection == 2 && !axis.HasValue
                ? DataSelection.ForView(kind, SelectionView.InverseGrid)
                : new(kind, axis, projection: projection);
        }
        return new(selection, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(selection, [.. inputs]));
    }
}
