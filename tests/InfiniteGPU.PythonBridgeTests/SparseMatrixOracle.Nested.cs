using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class SparseMatrixOracle
{
    private static Example BatchExample(LibrarySchema schema)
    {
        static FxTensor F(int[] dimensions, params float[] values) =>
            new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static FxTensor I(int[] dimensions, params long[] values) =>
            new(FxElementType.Int64, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

        if (AtenOperations.IsJagged(schema))
        {
            bool fromPad = schema.Name == "_nested_from_padded_tensor";
            bool lengths = schema.Name == "_nested_get_lengths";
            var flat = F([3, 2], 1, 2, 3, 4, 5, 6);
            var offsets = I([3], 0, 1, 3);
            var parts = I([2], 1, 2);
            var right = fromPad ? F([2, 2, 2], 1, 2, 41, 42, 3, 4, 5, 6) : flat;
            var nodes = new List<FxStep>();
            FxTensor[] supplied = lengths ? [right, offsets, parts] : [right, offsets];
            if (schema is { Name: "_nested_view_from_jagged_copy", WritesState: true })
            {
                var jaggedView = new FxAtenCall(schema.Name, "", [0, 1, 2], new());
                return new(supplied, new(0, 2,
                    [new(FxOp.Aten, 1, Call: new("_nested_get_jagged_dummy", "", [1], new())),
                     new(FxOp.Aten, 0, Call: jaggedView),
                     new(FxOp.Aten, 0, Call: jaggedView with { Overload = "out", Slots = [0, 1, 2, 3] }),
                     new(FxOp.Aten, 4, Call: new("_nested_get_values_copy", "", [4], new()))], [5]), flat);
            }
            if (schema.WritesState)
                nodes.Add(new(FxOp.Aten, 0, Call: new("new_zeros", "", [0],
                    new(new AtenIntegers("size", [3, 2]), new AtenType("dtype", ScalarType.Float32)))));
            int witness = supplied.Length + nodes.Count;
            nodes.Add(new(FxOp.Aten, 1, Call: new("_nested_get_jagged_dummy", "", [1], new())));
            string view = fromPad || schema.Name == "_nested_view_from_jagged_copy" ?
                schema.Name : "_nested_view_from_jagged";
            nodes.Add(new(FxOp.Aten, 0, Call: new(view, "", lengths ? [0, 1, witness, 2] : [0, 1, witness],
                fromPad ? new(new AtenInteger("sum_S", 3)) : new())));
            string projection = schema.Name is "_nested_get_offsets" or "_nested_get_lengths" or
                "_nested_get_values" ? schema.Name : "_nested_get_values_copy";
            nodes.Add(new(FxOp.Aten, witness + 1, Call: new(projection, schema.Overload,
                schema.WritesState ? [witness + 1, supplied.Length] : [witness + 1], new())));
            if (schema.WritesState || schema.Name == "_nested_get_values")
                nodes.Add(new(FxOp.Aten, witness + 2, Call: new("clone", "", [witness + 2], new())));
            return new(supplied, new(0, supplied.Length, nodes, [supplied.Length + nodes.Count - 1]),
                lengths ? parts : projection == "_nested_get_offsets" ? offsets : flat);
        }

        bool source = AtenOperations.IsBatchSource(schema), update = AtenOperations.IsBatchTransform(schema);
        bool projectsBatch = AtenOperations.IsBatchProjection(schema);
        var producer = source ? schema : AtenOperations.Resolve("_nested_from_padded", "")!;
        var padded = F([2, 3, 2], 1, 2, 41, 42, 43, 44, 3, 4, 5, 6, 51, 52);
        var sizes = I([2, 2], 1, 2, 2, 2);
        var missing = F([2, 3, 2], 1, 2, -2, -2, -2, -2, 3, 4, 5, 6, -2, -2);
        var packed = new AtenArguments(new AtenNumber("padding", -2), new AtenIntegers("output_size", [2, 3, 2]));
        if (schema.Name == "_nested_sum_backward")
        {
            FxTensor[] tensors = [F([2, 3, 1], 4, 7, 9, 6, 8, 2), I([2, 2], 1, 1, 2, 1), padded, sizes];
            FxStep[] graph =
            [
                new(FxOp.Aten, 0, Call: new("_nested_from_padded", "", [0, 1], new())),
                new(FxOp.Aten, 2, Call: new("_nested_from_padded", "", [2, 3], new())),
                new(FxOp.Aten, 4, Call: new(schema.Name, "", [4, 5],
                    new(new AtenIntegers("dim", [2]), new AtenFlag("keepdim", true)))),
                new(FxOp.Aten, 6, Call: new("nested_to_padded_tensor", "", [6], packed))
            ];
            return new(tensors, new(0, 4, graph, [7]), F([2, 3, 2], 4, 4, -2, -2, -2, -2, 6, 6, 8, 8, -2, -2));
        }
        List<FxTensor> inputs = producer.Name switch
        {
            "_nested_tensor_from_mask" => [padded, new(FxElementType.Bool, [2, 3], [1, 0, 0, 1, 1, 0])],
            "_nested_tensor_from_tensor_list" => [F([1, 2], 1, 2), F([2, 2], 3, 4, 5, 6)],
            "_nested_view_from_buffer" or "_nested_view_from_buffer_copy" =>
                [F([6], 1, 2, 3, 4, 5, 6), sizes, I([2, 2], 2, 1, 2, 1), I([2], 0, 2)],
            _ => [padded, sizes]
        };
        int producers = inputs.Count;
        var options = schema.Name == "to_padded_tensor" ? packed : new AtenArguments();
        FxTensor expected = missing;
        switch (schema.Name)
        {
            case "_nested_from_padded_and_nested_example":
                inputs.Add(F([2, 3, 2], 6, 5, 9, 8, 7, 6, 4, 3, 2, 1, 8, 9));
                expected = F([2, 3, 2], 6, 5, -2, -2, -2, -2, 4, 3, 2, 1, -2, -2);
                break;
            case "_nested_select_backward":
                inputs.Add(F([2, 2], 4, -2, 1, 6));
                options = new(new AtenInteger("dim", 0), new AtenInteger("index", 1));
                expected = F([2, 3, 2], 0, 0, -2, -2, -2, -2, 4, -2, 1, 6, -2, -2);
                break;
            case "_nested_tensor_size": expected = sizes; break;
            case "_nested_tensor_strides": expected = I([2, 2], 2, 1, 2, 1); break;
            case "_nested_tensor_storage_offsets": expected = I([2], 0, 2); break;
            case "_nested_tensor_softmax_with_shape":
                inputs.Add(F([2, 1, 3, 3], 8, 4, 5, 6, 7, 8, 9, 7, 6, 3, 3, 9, -4, -4, 8, 1, 2, 3));
                expected = F([2, 1, 3, 3], 1, 0, 0, 0, 0, 0, 0, 0, 0, .5f, .5f, 0, .5f, .5f, 0, 0, 0, 0);
                break;
        }
        var steps = new List<FxStep>();
        if (schema.WritesState)
            steps.Add(new(FxOp.Aten, 0, Call: new("new_zeros", "", [0],
                new(new AtenIntegers("size", [.. expected.Shape.Select(n => (long)n)]),
                    new AtenType("dtype", expected.Type == FxElementType.Float32 ? ScalarType.Float32 : ScalarType.Int64)))));
        int batch = inputs.Count + steps.Count;
        steps.Add(new(FxOp.Aten, 0, Call: new(producer.Name, producer.Overload,
            [.. Enumerable.Range(0, producers)], new())));
        if (!source && schema.Name != "nested_to_padded_tensor")
        {
            int[] operands = projectsBatch ? [batch] : [producers, batch];
            if (schema.WritesState) operands = [.. operands, inputs.Count];
            steps.Add(new(FxOp.Aten, operands[0], Call: new(schema.Name, schema.Overload, operands, options)));
            batch++;
        }
        if (source || update || schema.Name == "nested_to_padded_tensor")
            steps.Add(new(FxOp.Aten, batch, Call: new("nested_to_padded_tensor", "", [batch], packed)));
        else if (schema.WritesState)
            steps.Add(new(FxOp.Aten, batch, Call: new("clone", "", [batch], new())));
        return new([.. inputs], new(0, inputs.Count, steps, [inputs.Count + steps.Count - 1]), expected);
    }
}
