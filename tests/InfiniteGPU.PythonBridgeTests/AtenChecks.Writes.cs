using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AtenChecks
{
    private static void ExerciseWrite(IRegionExecutor executor, LibrarySchema schema, OperationKind kind,
        List<TensorSpec> specs, List<byte[]> data, AtenArguments arguments)
    {
        var pure = AtenOperations.FunctionalEquivalent(schema) ?? throw new InvalidDataException("No functional match.");
        try
        {
            AtenOperations.BindCall(schema, specs, arguments, internalView: true);
            throw new InvalidDataException("A direct ATen write bypassed the graph check.");
        }
        catch (NotSupportedException) { }
        var inputs = specs.Select((s, i) => new FxTensor(s.Type == ScalarType.Bool ? FxElementType.Bool : FxElementType.Float32,
            [.. s.Dimensions.Select(n => checked((int)n))], data[i])).ToArray();
        byte[] source = [.. data[0]];
        int destination = inputs.Length;
        int[] slots = schema.Inputs[^1].Out ? [.. Enumerable.Range(0, inputs.Length), destination]
            : [destination, .. Enumerable.Range(1, inputs.Length - 1)];
        var call = new FxAtenCall(schema.Name, schema.Overload, slots, arguments);
        FxRegion region = new(0, inputs.Length,
            [Clone(0), new(FxOp.Aten, slots[0], Call: call), Clone(destination + 1)], [destination + 2]);
        var binding = new FxBinding(region, inputs, 4096, default);
        if (binding.Program.Steps[1].Operation.Kind != kind)
            throw new InvalidDataException("Unexpected operation after the private write.");
        var runtime = new FxRegionExecutor(executor, default, 4096);
        var result = runtime.Execute(region, inputs, default).Single();
        if (!source.AsSpan().SequenceEqual(data[0]) || !result.Shape.AsSpan().SequenceEqual(inputs[0].Shape) ||
            result.Type != inputs[0].Type) throw new InvalidDataException("A write leaked or changed its destination.");
        CheckValue(kind, result.Data, pure.Name);
    }

    private static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));

    private static void RejectVisibleWrites()
    {
        var x = new FxTensor(FxElementType.Float32, [1, 2], new byte[8]);
        var y = new FxTensor(FxElementType.Float32, [2, 2], new byte[16]);
        static FxStep Write(int slot) => new(FxOp.Aten, slot, Call: new("relu_", "", [slot], new()));
        var valid = new FxRegion(0, 1, [Clone(0), Write(1), new(FxOp.Sin, 2)], [3]);
        Reject(valid, [x], RegionPhase.Forward);
        Reject(valid, [x], RegionPhase.Backward);
        Reject(new(0, 1, [Write(0), new(FxOp.Sin, 1)], [2]), [x]);
        Reject(new(0, 1, [Clone(0), new(FxOp.Aten, 1,
            Call: new("rrelu_", "", [1], new(new AtenFlag("training", true)))), Clone(2)], [3]), [x]);
        Reject(new(0, 1, [Clone(0), new(FxOp.Aten, 1,
            Call: new("cumsum_", "", [1], new(new AtenInteger("dim", -1)))), Clone(2)], [3]), [x], RegionPhase.Forward);
        Reject(new(0, 1, [Clone(0), new(FxOp.Aten, 1,
            Call: new("cumprod_", "", [1], new(new AtenInteger("dim", -1)))), Clone(2)], [3]), [x], RegionPhase.Forward);
        Reject(valid with { Outputs = [1, 3] }, [x]);
        Reject(valid with { Outputs = [2, 3] }, [x]);
        Reject(valid with { Steps = [new(FxOp.Transpose2D, 0), Write(1), new(FxOp.Sin, 2)] }, [x]);
        Reject(new(0, 1, [Clone(0), new(FxOp.Aten, 1, Call: new("atleast_2d", "", [1], new())),
            Write(2), new(FxOp.Sin, 3)], [4]), [x]);
        Reject(new(0, 1, [new(FxOp.Transpose2D, 0), new(FxOp.Neg, 1),
            new(FxOp.Aten, 2, Call: new("as_strided_copy", "", [2],
                new(new AtenIntegers("size", [2]), new AtenIntegers("stride", [1]))))], [3]), [x]);
        Reject(valid with { Steps = [Clone(0), Write(1), new(FxOp.Transpose2D, 2), new(FxOp.Sin, 3)], Outputs = [4] }, [x]);
        Reject(valid with { Steps = [Clone(0), Write(1), new(FxOp.Add, 1, 2)] }, [x]);
        Reject(valid with { Steps = [Clone(0), Write(1), new(FxOp.Add, 2, 2)] }, [x]);
        Reject(valid with { Steps = [Clone(0), Write(1), new(FxOp.Sin, 1)] }, [x]);
        Reject(new(0, 2, [Clone(0), new(FxOp.Aten, 2, Call: new("add_", "Tensor", [2, 1], new())),
            new(FxOp.Sin, 3)], [4]), [x, y]);

        static FxStep Out(int destination) => new(FxOp.Aten, 0,
            Call: new("sin", "out", [0, destination], new()));
        Reject(new(0, 2, [Out(1), new(FxOp.Cos, 2)], [3]), [x, x]);
        Reject(new(0, 2, [new(FxOp.Aten, 0,
            Call: new("remainder", "Scalar_Tensor_out", [0, 1], new(new AtenNumber("self", .75)))), Clone(2)], [3]), [x, x]);
        Reject(new(0, 2, [Clone(1), Out(2), new(FxOp.Cos, 3)], [4]), [x, x]);
        Reject(new(0, 1, [new(FxOp.Neg, 0), Out(1), new(FxOp.Cos, 2)], [3]), [x]);
        Reject(new(0, 1, [Clone(0), Out(1), new(FxOp.Cos, 2)], [1, 3]), [x]);
        Reject(new(0, 1, [Clone(0), Out(1), new(FxOp.Cos, 2)], [3]), [x], RegionPhase.Forward);
        Reject(new(0, 1, [Clone(0), Out(1), new(FxOp.Add, 1, 2)], [3]), [x]);
        Reject(new(0, 2, [Clone(0), new(FxOp.Aten, 0, Call: new("add", "out", [0, 1, 2], new())),
            new(FxOp.Sin, 3)], [4]), [x, y]);

        static FxStep Product(int source, int right) => new(FxOp.Aten, source,
            Call: new("mm", "out", [source, right, 2], new()));
        Reject(new(0, 2, [Clone(0), Product(2, 1), Clone(3)], [4]), [y, y]);
        Reject(new(0, 2, [Clone(0), Product(0, 2), Clone(3)], [4]), [y, y]);
        Reject(new(0, 2, [Clone(0), Product(0, 1), Clone(3)], [4]), [y, y], RegionPhase.Forward);
        Reject(new(0, 2, [Clone(0), Product(0, 1), Clone(3)], [4]),
            [y, new FxTensor(FxElementType.Float32, [2, 1], new byte[8])]);

        var image = new FxTensor(FxElementType.Float32, [1, 1, 2, 3], new byte[24]);
        var kernel = new FxTensor(FxElementType.Float32, [1, 1, 1, 1], new byte[4]);
        var bias = new FxTensor(FxElementType.Float32, [1], new byte[4]);
        static FxStep Transpose(int source, int size = 1) => new(FxOp.Aten, source,
            Call: new("slow_conv_transpose2d", "out", [source, 1, 2, 3], new(new AtenIntegers("kernel_size", [size, size]))));
        Reject(new(0, 3, [Clone(0), Transpose(3), Clone(4)], [5]), [image, kernel, bias]);
        Reject(new(0, 2, [Clone(0), new(FxOp.Aten, 2,
            Call: new("slow_conv_transpose2d", "out", [2, 1, 2], new(new AtenIntegers("kernel_size", [1, 1])))),
            Clone(3)], [4]), [image, kernel]);
        Reject(new(0, 3, [Clone(0), Transpose(0), Clone(4)], [5]), [image, kernel, bias], RegionPhase.Forward);
        Reject(new(0, 3, [Clone(0), Transpose(0, 2), Clone(4)], [5]),
            [image, new FxTensor(FxElementType.Float32, [1, 1, 2, 2], new byte[16]), bias]);

        static void Reject(FxRegion region, FxTensor[] inputs, RegionPhase phase = RegionPhase.Inference)
        {
            try { _ = new FxBinding(region, inputs, 4096, default, phase); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("An observable or shape-changing ATen write was admitted.");
        }
    }
}
