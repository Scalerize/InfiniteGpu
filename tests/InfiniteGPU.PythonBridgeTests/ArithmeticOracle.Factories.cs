using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ArithmeticOracle
{
    internal static bool IsFactory(LibrarySchema schema) => AtenOperations.IsPrivateFactory(schema) &&
        (schema.WritesState || schema.Name is "linspace" or "logspace" or "tril_indices" or "triu_indices" or
            "_efficientzerotensor");

    private static Case SampleFactory(LibrarySchema schema)
    {
        bool output = schema.WritesState;
        var pure = output ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        var inputs = new List<FxTensor>();
        var args = new List<AtenArgument>();
        FxTensor expected;
        if (pure.Name is "linspace" or "logspace")
        {
            void Endpoint(string key, int value)
            {
                if (pure.Inputs.Any(p => p.Name == key))
                    inputs.Add(new(FxElementType.Float32, [], BitConverter.GetBytes((float)value)));
                else args.Add(new AtenInteger(key, value));
            }
            Endpoint("start", -2);
            Endpoint("end", 2);
            args.Add(new AtenInteger("steps", 5));
            if (pure.Name == "logspace") args.Add(new AtenNumber("base", 2));
            expected = Tensor(FxElementType.Float32, pure.Name == "linspace" ? [-2, -1, 0, 1, 2] : [.25, .5, 1, 2, 4]);
        }
        else if (pure.Name is "triu_indices" or "tril_indices")
        {
            bool upper = pure.Name == "triu_indices";
            args.Add(new AtenInteger("row", 2));
            args.Add(new AtenInteger("col", 3));
            expected = new(FxElementType.Int64, [2, upper ? 5 : 3],
                Tensor(FxElementType.Int64, upper ? [0, 0, 0, 1, 1, 0, 1, 2, 1, 2] : [0, 1, 1, 0, 0, 1]).Data);
        }
        else if (pure.Name == "range" && pure.Overload == "step")
        {
            args.AddRange([new AtenInteger("start", 9), new AtenInteger("end", 2), new AtenInteger("step", -3)]);
            expected = Tensor(FxElementType.Float32, [9, 6, 3]);
        }
        else if (pure.Name == "eye")
        {
            args.Add(new AtenInteger("n", 2));
            if (pure.Overload == "m") args.Add(new AtenInteger("m", 3));
            expected = new(FxElementType.Float32, [2, pure.Overload == "m" ? 3 : 2],
                Tensor(FxElementType.Float32, pure.Overload == "m" ? [1, 0, 0, 0, 1, 0] : [1, 0, 0, 1]).Data);
        }
        else if (pure.Name is "zeros" or "_efficientzerotensor")
        {
            args.Add(new AtenIntegers("size", [2, 3]));
            if (pure.Overload == "names") args.Add(new AtenNone("names"));
            expected = new(FxElementType.Float32, [2, 3], new byte[24]);
        }
        else
        {
            var source = FactoryOracle.AllocationSource(pure);
            args.AddRange(source.Arguments.Values);
            expected = source.Expected;
        }

        var steps = new List<FxStep>();
        var slots = Enumerable.Range(0, inputs.Count).ToList();
        if (output)
        {
            var shape = new AtenIntegers("size", expected.Shape.Select(d => (long)d).ToArray());
            var type = new AtenType("dtype", expected.Type == FxElementType.Int64 ? ScalarType.Int64 : ScalarType.Float32);
            FxAtenCall temporary = inputs.Count == 0 ? new("zeros", "", [], new(shape, type)) :
                new("new_zeros", "", [0], new(shape, type));
            steps.Add(new(FxOp.Aten, inputs.Count == 0 ? -1 : 0, Call: temporary));
            slots.Add(inputs.Count);
        }
        steps.Add(new(FxOp.Aten, slots.Count == 0 ? -1 : slots[0],
            Call: new(schema.Name, schema.Overload, [.. slots], new([.. args]))));
        int result = inputs.Count + steps.Count - 1;
        if (output || pure.Name == "_efficientzerotensor")
        {
            steps.Add(new(FxOp.Aten, result, Call: new("clone", "", [result], new())));
            ++result;
        }
        return new([.. inputs], new(0, inputs.Count, steps, [result]), expected);
    }
}
