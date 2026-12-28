using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ArithmeticOracle
{
    internal const int PrecisionCalls = 9;
    private static bool IsPrecision(LibrarySchema schema) => schema.Name is "_cast_Double" or "float_power" or "float_power_";

    private static Case PrecisionSample(LibrarySchema schema)
    {
        bool output = schema.Inputs[^1].Out;
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        var values = new double[] { -3, -2, -1, -0d, 0, .5, 1, 2, 3, 5, 8, 11 };
        var shape = new[] {2, 2, 3};
        if (pure.Name == "_cast_Double")
            return new([Tensor(FxElementType.Float32, values) with {Shape = shape}],
                new(0, 1, [new(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, [0], new()))], [1]),
                Doubles(shape, values));

        bool scalarBase = pure.Overload == "Scalar";
        bool exponent = pure.Overload == "Tensor_Scalar";
        if (scalarBase) values[5] = 4;
        if (!scalarBase)
        {
            values[6] = 1.0000000000000002;
            values[7] = .9999999999999999;
        }
        var inputs = new List<FxTensor> { Doubles(shape, values) };
        if (pure.Inputs.Length == 2)
            inputs.Add(Tensor(FxElementType.Float32, [1, 2, 3]));
        var args = scalarBase ? new AtenArguments(new AtenNumber("self", 2)) :
            exponent ? new AtenArguments(new AtenNumber("exponent", 2)) : new();
        var steps = new List<FxStep>();
        var slots = Enumerable.Range(0, inputs.Count).ToList();
        if (schema.WritesState)
        {
            steps.Add(new(FxOp.Aten, 0, Call: new("clone", "", [0], new())));
            if (output) slots.Add(inputs.Count);
            else slots[0] = inputs.Count;
        }
        steps.Add(new(FxOp.Aten, slots[0], Call: new(schema.Name, schema.Overload, [..slots], args)));
        if (schema.WritesState)
        {
            int written = inputs.Count + steps.Count - 1;
            steps.Add(new(FxOp.Aten, written, Call: new("clone", "", [written], new())));
        }
        for (int i = 0; i < values.Length; ++i)
            values[i] = scalarBase ? Math.ScaleB(1, (int)values[i]) :
                exponent ? values[i] * values[i] : Math.Pow(values[i], i % 3 + 1);
        return new([.. inputs], new(0, inputs.Count, steps, [inputs.Count + steps.Count - 1]), Doubles(shape, values));

        static FxTensor Doubles(int[] shape, double[] x) =>
            new(FxElementType.Float64, shape, MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
    }

    private static void CompareDoubles(LibrarySchema schema, byte[] reference, byte[] actual)
    {
        var a = MemoryMarshal.Cast<byte, double>(reference);
        var b = MemoryMarshal.Cast<byte, double>(actual);
        for (int i = 0; i < a.Length; ++i)
        {
            if (double.IsNaN(a[i]) && double.IsNaN(b[i])) continue;
            if (BitConverter.DoubleToInt64Bits(a[i]) == BitConverter.DoubleToInt64Bits(b[i])) continue;
            if (a[i] == 0 || !double.IsFinite(a[i]) || !double.IsFinite(b[i]) ||
                Math.Abs(a[i] - b[i]) > 2e-15 * Math.Abs(a[i]))
                throw new InvalidDataException($"FP64 mismatch for {schema.Signature} at {i}: {a[i]:R} vs {b[i]:R}.");
        }
    }
}
