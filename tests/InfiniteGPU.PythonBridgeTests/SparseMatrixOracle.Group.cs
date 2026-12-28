using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class SparseMatrixOracle
{
    private static Example GroupExample(LibrarySchema schema)
    {
        static FxTensor F(int[] dimensions, params float[] values) =>
            new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var inputs = new List<FxTensor>();
        var steps = new List<FxStep>();
        void Coo(int m, int n, long[] coordinates, params float[] values)
        {
            int start = inputs.Count;
            inputs.Add(new(FxElementType.Int64, [2, values.Length], MemoryMarshal.AsBytes(coordinates.AsSpan()).ToArray()));
            inputs.Add(F([values.Length], values));
            steps.Add(new(FxOp.Aten, start, Call: new("sparse_coo_tensor", "indices_size", [start, start + 1],
                new(new AtenIntegers("size", [m, n]), new AtenFlag("is_coalesced", true)))));
        }

        AtenArguments arguments = new();
        FxTensor expected;
        if (schema.Name is "_sparse_softmax_backward_data" or "_sparse_log_softmax_backward_data")
        {
            long[] coordinates = [0, 0, 2, 0, 2, 1];
            Coo(3, 3, coordinates, 1, 3, 8);
            bool log = schema.Name == "_sparse_log_softmax_backward_data";
            float half = log ? -MathF.Log(2) : .5f;
            Coo(3, 3, coordinates, half, half, log ? 0 : 1);
            Coo(3, 3, coordinates, .25f, .25f, -3);
            arguments = new(new AtenInteger("dim", 1));
            expected = F([3, 3], log ? -1 : -.5f, 0, log ? 1 : .5f, 0, 0, 0, 0, 0, 0);
        }
        else if (schema.Name == "sspaddmm")
        {
            Coo(2, 2, [0, 1, 0, 1], 2, -4);
            Coo(2, 3, [0, 0, 1, 0, 2, 1], 2, 1, -3);
            inputs.Add(F([3, 2], 1, 2, 3, 4, 5, 6));
            arguments = new(new AtenNumber("alpha", 2), new AtenNumber("beta", .5));
            expected = F([2, 2], 15, 20, -18, -26);
        }
        else
        {
            Coo(2, 3, [0, 0, 1, 0, 2, 1], 2, 1, -3);
            switch (schema.Name)
            {
                case "_sparse_sparse_matmul":
                    Coo(3, 2, [0, 1, 2, 0, 1, 0], 5, 3, -1);
                    expected = F([2, 2], 9, 0, 0, -9);
                    break;
                case "resize_as_sparse":
                    Coo(3, 4, [1, 3], 12);
                    expected = F([3, 4], 2, 0, 1, 0, 0, -3, 0, 0, 0, 0, 0, 0);
                    break;
                case "_sparse_mask_projection":
                    Coo(2, 3, [0, 1, 2, 0], -4, 17);
                    expected = F([2, 3], 0, 0, 1, 0, 0, 0);
                    break;
                case "copy_sparse_to_sparse":
                    Coo(2, 3, [0, 1, 2, 0], -4, 17);
                    expected = F([2, 3], 0, 0, -4, 17, 0, 0);
                    break;
                default: throw new InvalidDataException();
            }
        }
        int value = inputs.Count + steps.Count;
        int[] operands = [.. Enumerable.Range(inputs.Count, steps.Count)];
        if (schema.Name == "sspaddmm") operands = [.. operands, inputs.Count - 1];
        steps.Add(new(FxOp.Aten, operands[0], Call: new(schema.Name, schema.Overload, operands, arguments)));
        steps.Add(new(FxOp.Aten, value, Call: new("to_dense", "", [value], new())));
        return new([.. inputs], new(0, inputs.Count, steps, [value + 1]), expected);
    }
}
