using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ArithmeticOracle
{
    internal const int DenseViewCalls = 8;

    private static bool IsDenseView(LibrarySchema schema) =>
        schema.Name is "diagflat" or "numpy_T" or "as_strided_scatter" ||
        schema.Name is "view" or "view_copy" && schema.Overload is "dtype" or "dtype_out";

    private static Case DenseViewSample(LibrarySchema schema)
    {
        var input = Tensor(FxElementType.Float32, [1, -3, 5, 2, -4, 6]) with { Shape = [2, 1, 3] };
        var steps = new List<FxStep>();
        if (schema.Name == "as_strided_scatter")
        {
            var source = Tensor(FxElementType.Float32, [8, 9, 10, 11]) with { Shape = [2, 1, 2] };
            if (schema.WritesState) steps.Add(new(FxOp.Aten, 0, Call: new("clone", "", [0], new())));
            var selection = new AtenArguments(new AtenIntegers("size", [2, 1, 2]), new AtenIntegers("stride", [3, 3, 2]));
            steps.Add(new(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload,
                schema.WritesState ? [0, 1, 2] : [0, 1], selection)));
            if (schema.WritesState) steps.Add(new(FxOp.Aten, 3, Call: new("clone", "", [3], new())));
            return new([input, source], new(0, 2, steps, [1 + steps.Count]),
                Tensor(FxElementType.Float32, [8, -3, 9, 10, -4, 11]) with { Shape = [2, 1, 3] });
        }
        var args = new AtenArguments();
        FxTensor expected;
        if (schema.Name == "diagflat")
        {
            args = new(new AtenInteger("offset", -1));
            double[] values = new double[49];
            double[] diagonal = [1, -3, 5, 2, -4, 6];
            for (int i = 0; i < diagonal.Length; i++) values[7 + i * 8] = diagonal[i];
            expected = Tensor(FxElementType.Float32, values) with { Shape = [7, 7] };
        }
        else if (schema.Name == "numpy_T")
            expected = Tensor(FxElementType.Float32, [1, 2, -3, -4, 5, 6]) with { Shape = [3, 1, 2] };
        else
        {
            input = Tensor(FxElementType.Float32, [-0d, 1, float.NegativeInfinity, -2, float.NaN, float.Epsilon])
                with { Shape = [2, 3] };
            bool toInteger = schema.Name == "view_copy";
            expected = input with { Type = toInteger ? FxElementType.Int32 : FxElementType.Float32 };
            if (!toInteger) input = input with { Type = FxElementType.Int32 };
            args = new(new AtenType("dtype", toInteger ? ScalarType.Int32 : ScalarType.Float32));
        }
        if (schema.WritesState)
            steps.Add(new(FxOp.Aten, 0, Call: new("new_zeros", "", [0], new(
                new AtenIntegers("size", [2, 3]), new AtenType("dtype", ScalarType.Int32)))));
        steps.Add(new(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, schema.WritesState ? [0, 1] : [0], args)));
        if (schema.Name == "numpy_T")
            steps.Add(new(FxOp.Aten, 1, Call: new("contiguous", "", [1], new())));
        if (schema.WritesState || schema.Name is "numpy_T" or "view")
            steps.Add(new(FxOp.Aten, steps.Count, Call: new("clone", "", [steps.Count], new())));
        return new([input], new(0, 1, steps, [steps.Count]), expected);
    }
}
