using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static class BitOracle
{
    internal const int ShiftWrites = 8;
    internal const int ShiftOutputs = 10;
    internal const int Count = 67;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "signed integer bitwise", Count, AtenOperations.IsBitwise, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        var kind = AtenOperations.Kind(pure) switch
        {
            OperationKind.Not => OperationKind.BitwiseNot,
            OperationKind.And => OperationKind.BitwiseAnd,
            OperationKind.Or => OperationKind.BitwiseOr,
            OperationKind.Xor => OperationKind.BitwiseXor,
            OperationKind.BitShift => OperationKind.BitShift,
            _ => throw new InvalidDataException()
        };
        bool shift = kind == OperationKind.BitShift;
        bool right = pure.Name is "__rshift__" or "bitwise_right_shift";
        long[] x = [long.MinValue, long.MaxValue, -1, 0, -865, 129, -3689394828765921199, 4162928152034188011];
        long[] y = shift ? [0, 1, 63, 40, 4, 33, 5, 16] : [1, -3, 5, 7, long.MaxValue, long.MinValue, 0, -133];
        long scalar = shift ? 5 : -2026568462306115085;
        var inputs = new List<FxTensor>();
        var args = new List<AtenArgument>();
        if (pure.Attributes is [{ Name: "self" }])
        {
            Array.Fill(x, -2026568462306115085L);
            args.Add(new AtenInteger("self", x[0]));
        }
        else inputs.Add(Tensor(x));
        if (pure.Attributes is [{ Name: "other" }])
        {
            Array.Fill(y, scalar);
            args.Add(new AtenInteger("other", scalar));
        }
        else if (kind != OperationKind.BitwiseNot) inputs.Add(Tensor(y));

        long[] values = new long[x.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = kind switch
            {
                OperationKind.BitwiseNot => ~x[i],
                OperationKind.BitwiseAnd => x[i] & y[i],
                OperationKind.BitwiseOr => x[i] | y[i],
                OperationKind.BitwiseXor => x[i] ^ y[i],
                OperationKind.BitShift => right ? x[i] >> (int)y[i] : x[i] << (int)y[i],
                _ => throw new InvalidDataException()
            };
        yield return new([.. inputs], new([.. args]), []) { Integers = values, ResolvedKind = kind };
    }

    internal static void CheckWideConstants(IRegionExecutor runtime)
    {
        const long high = 1L << 55;
        var source = Tensor([long.MinValue, long.MaxValue, -1, 0, 1, 2, 3, 4]);
        var region = new FxRegion(0, 1, [Xor(0, 37), Xor(1, high | 37)], [2]);
        var result = new FxRegionExecutor(runtime, default, 1024).Execute(region, [source], default).Single();
        var values = MemoryMarshal.Cast<byte, long>(source.Data);
        var actual = MemoryMarshal.Cast<byte, long>(result.Data);
        for (int i = 0; i < values.Length; i++)
            if (actual[i] != (values[i] ^ high))
                throw new InvalidDataException("Two integer literals with distinct high bits were merged.");
        var bad = new FxAtenCall("bitwise_left_shift", "Tensor_Scalar", [0], new(new AtenInteger("other", 64)));
        try
        {
            _ = new FxBinding(new(1, 1, [new(FxOp.Aten, 0, Call: bad)], [1]), [source], 1024, default);
            throw new InvalidOperationException("An unchecked shift escaped to an execution provider.");
        }
        catch (InvalidDataException) { }

        static FxStep Xor(int slot, long scalar) => new(FxOp.Aten, slot,
            Call: new("bitwise_xor", "Scalar", [slot], new(new AtenInteger("other", scalar))));
    }

    private static FxTensor Tensor(long[] values) =>
        new(FxElementType.Int64, [2, 4], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
