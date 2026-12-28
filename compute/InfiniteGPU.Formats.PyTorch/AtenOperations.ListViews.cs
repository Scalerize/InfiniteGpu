using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    /// <summary>One view per list item. The original tensors stay live for the duration of the region.</summary>
    public static bool IsListView(LibrarySchema schema) =>
        schema is { Name: "unflatten_dense_tensors", Overload: "", WritesState: false,
            Inputs: [{ Type: "Tensor", List: false }, { Type: "List[Tensor]", List: true, Out: false }],
            Outputs: [{ Type: "List[Tensor]", List: true, Out: false }] } ||
        (schema.Name, schema.Overload) is ("atleast_1d" or "atleast_2d" or "atleast_3d", "Sequence")
            or ("broadcast_tensors" or "_to_cpu", "") or ("meshgrid", "" or "indexing") &&
        schema is { WritesState: false, Inputs: [{ Type: "List[Tensor]", List: true, Out: false }],
            Outputs: [{ Type: "List[Tensor]", List: true, Out: false }] };

    public static int ViewCount(LibrarySchema schema, int slots)
    {
        int count = slots - (schema.Name == "unflatten_dense_tensors" ? 1 : 0);
        if (slots > 64 || count < 1 || !IsListView(schema)) throw Invalid();
        return count;
    }

    private static AtenBinding ListView(LibrarySchema schema, OperationKind kind, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, int port, int count)
    {
        if (count != ViewCount(schema, inputs.Count) || (uint)port >= count) throw Invalid();
        if (inputs.Any(t => t.Type != ScalarType.Float32)) throw Unsupported();
        var tensors = new TensorSequence<TensorSpec>([.. inputs]);
        if (schema.Name == "unflatten_dense_tensors")
        {
            TensorSpec flat = tensors.At(0), target = tensors.At(port + 1);
            long offset = 0, bytes = 0;
            for (int i = 1; i <= count; ++i)
            {
                if (i == port + 1) offset = bytes / sizeof(float);
                bytes += tensors.At(i).Bytes;
            }
            if (flat.Dimensions.Length != 1 || bytes != flat.Bytes) throw Invalid();
            var section = new FlatSection(offset, target.Dimensions.AsSpan());
            return new(section, [0], [], RegionShapes.Infer(section, [flat]));
        }
        var selected = tensors.At(port);
        if (schema.Name == "_to_cpu")
            return new(new TensorOperation(OperationKind.Identity), [port], [], selected);
        PortableOperation operation;
        if (kind == OperationKind.MeshGrid)
        {
            if (tensors.Count > 8 || tensors.Items.Any(item => item.Dimensions.Length > 1)) throw Invalid();
            bool xy = arguments.Get("indexing") switch
            {
                null or AtenText { Value: "ij" } => false,
                AtenText { Value: "xy" } => true,
                _ => throw Invalid()
            };
            long[] shape = [.. tensors.Items.Select(t => (long)t.Bytes / sizeof(float))];
            int axis = port;
            if (xy && shape.Length >= 2)
            {
                (shape[0], shape[1]) = (shape[1], shape[0]);
                if (port < 2) axis = 1 - port;
            }
            operation = new MeshCoordinate(shape, axis);
        }
        else if (kind == OperationKind.Expand)
        {
            long[] shape = [];
            foreach (var item in tensors.Items)
                shape = TensorDimensions.Broadcast(shape, item.Dimensions.AsSpan()) ?? throw Invalid();
            operation = new ShapeTransform(kind, shape);
        }
        else operation = ShapeCall(schema, kind, selected, arguments);
        return new(operation, [port], [], RegionShapes.Infer(operation, [selected]));
    }
}
