using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class XorReductionOracle
{
    internal const int Outputs = 1;

    private static FxTensor Input()
    {
        float[] x = [.. Enumerable.Range(0, 3 * 37).Select(i =>
            i % 11 == 0 ? -0.0f : ((i % 7) - 4.5f) * .25f)];
        return new(FxElementType.Float32, [3, 37], MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
    }

    private static void Check(FxTensor x, FxTensor actual)
    {
        if (actual.Type != FxElementType.UInt64 || actual.Shape is not [3, 1])
            throw new InvalidDataException("A reduction lost its unsigned result type or shape.");
        var data = MemoryMarshal.Cast<byte, float>(x.Data.AsSpan());
        var output = MemoryMarshal.Cast<byte, ulong>(actual.Data.AsSpan());
        for (int row = 0; row < 3; ++row)
        {
            ulong expected = 0;
            foreach (float item in data.Slice(row * 37, 37))
                expected ^= BitConverter.DoubleToUInt64Bits(item);
            if (expected != output[row]) throw new InvalidDataException("Incorrect XOR sum.");
        }
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var input = Input();
        var options = new AtenArguments(new AtenIntegers("dim", [-1]), new AtenFlag("keepdim", true));
        var calculate = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, "", [0], options));
        var write = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, "out", [0, 1], options));
        var clone = new FxStep(FxOp.Aten, 2, Call: new("clone", "", [2], new()));
        var region = schema.WritesState ? new FxRegion(0, 1, [calculate, write, clone], [3])
            : new FxRegion(0, 1, [calculate], [1]);
        var plan = FxBinding.ForExecution(region, [input], 4096, false, default);
        plan.Program.ValidateReachability();
        if (!ReferenceEquals(plan.Program.Steps[0].Contract?.Schema, schema))
            throw new InvalidDataException("Unsigned reduction lost its source identity.");
        Check(input, new FxRegionExecutor(runtime, default, 4096).Execute(region, [input], default).Single());
    }

    internal static void Compare(nint torch, nint aten, List<string> failures)
    {
        try
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var input = Input();
            var x = codec.Write(input);
            var args = f.Tuple([x, f.Tuple([f.Integer(-1)])]);
            var kwargs = f.Own(Api.PyDict_New());
            if (Api.PyDict_SetItemString(kwargs, "keepdim", f.Boolean(true)) != 0) throw Frame.Failed();
            var packet = f.Attr(aten, "hash_tensor");
            int remaining = 4096;
            var result = f.Own(Api.PyObject_Call(f.Attr(packet, "default"), args, kwargs));
            Check(input, codec.Read(result, ref remaining));
            if (Api.PyDict_SetItemString(kwargs, "out", f.Invoke(torch, "empty_like", result)) != 0)
                throw Frame.Failed();
            var written = f.Own(Api.PyObject_Call(f.Attr(packet, "out"), args, kwargs));
            Check(input, codec.Read(written, ref remaining));
            Console.Error.WriteLine("Compared two unsigned XOR reductions against the ATen CPU kernel.");
        }
        catch (Exception error) when (SignatureEvidence.MayContinue(error))
        {
            failures.Add($"hash_tensor CPU reference ({error.GetType().Name})");
        }
    }
}
