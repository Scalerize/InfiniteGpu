using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class FusedDropoutOracle
{
    internal const int Destinations = 1;

    private static FxTensor Data(int count)
    {
        float[] x = [.. Enumerable.Range(0, count).Select(i => (i - 19) * .125f)];
        x[0] = -0f;
        return new(FxElementType.Float32, [count], MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
    }

    private static FxRegion Graph(bool destinations, int count, float p)
    {
        FxStep Empty(ScalarType type) => new(FxOp.Aten, 0,
            Call: new("new_zeros", "", [0], new(new AtenIntegers("size", [count]), new AtenType("dtype", type))));
        var step = new FxStep(FxOp.Aten, 0, Call: new(AtenOperations.FusedDropout, destinations ? "out" : "",
            destinations ? [0, 1, 2] : [0], new(new AtenNumber("p", p))));
        var pair = step.TupleResults()!;
        static FxStep Copy(int input) => new(FxOp.Aten, input, Call: new("clone", "", [input], new()));
        return destinations
            ? new(0, 1, [Empty(ScalarType.Float32), Empty(ScalarType.UInt8), .. pair, Copy(3), Copy(4)], [5, 6])
            : new(0, 1, pair, [1, 2]);
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var executor = new FxRegionExecutor(runtime, default, 1 << 20);
        foreach (int n in new[] { 4, 33, 66, 132 })
        foreach (float keep in new[] { .25f, .5f, .8f, 1f })
        {
            var input = Data(n);
            var (region, tensors) = FxSampling.Reserve(Graph(schema.WritesState, n, keep), [input], default);
            if (tensors.Length != 2 || tensors[1].Type != FxElementType.UInt8) throw Invalid();
            var mask = tensors[1].Data;
            if (PhiloxDropout.Fill(0, 0, keep, mask) != 4 ||
                n == 4 && keep == .5f && !mask.AsSpan().SequenceEqual(new byte[] { 1, 0, 0, 0 })) throw Invalid();
            var outputs = executor.Execute(region, tensors, default);
            if (outputs is not [{ Type: FxElementType.Float32 } scaled, { Type: FxElementType.UInt8 } bytes] ||
                !mask.AsSpan().SequenceEqual(bytes.Data)) throw Invalid();
            var x = MemoryMarshal.Cast<byte, float>(input.Data);
            var y = MemoryMarshal.Cast<byte, float>(scaled.Data);
            for (int i = 0; i < n; ++i)
                if (BitConverter.SingleToInt32Bits(x[i] * mask[i] * (1f / keep)) !=
                    BitConverter.SingleToInt32Bits(y[i])) throw Invalid();
            mask[0] = 2;
            try { _ = FxBinding.ForExecution(region, tensors, 1 << 20, false, default); }
            catch (InvalidDataException) { continue; }
            throw Invalid();
        }
    }

    internal static void Compare(nint torch, nint aten, List<string> failures)
    {
        var executor = new FxRegionExecutor(new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, 1 << 20);
        foreach (bool destinations in new[] { false, true })
        {
            try
            {
                using var f = new Frame();
                var codec = new Tensors(f, torch);
                var stream = new DropoutStream();
                var generator = f.Attr(torch, "default_generator");
                ulong seed = Api.PyLong_AsUnsignedLongLong(f.Invoke(generator, "initial_seed"));
                var before = f.Invoke(generator, "get_state");
                var reference = f.Attr(f.Attr(aten, "native_dropout_backward"), "default");
                var input = Data(128);
                var graph = Graph(destinations, 128, .5f);
                for (ulong i = 0; i < 3; ++i)
                {
                    if (i == 2) stream.Reset(seed);
                    var result = FxSampling.Execute(torch, graph, [input], executor, default, stream);
                    var mask = new byte[128];
                    PhiloxDropout.Fill(seed, i == 1 ? 4UL : 0UL, .5f, mask);
                    if (!result[1].Data.AsSpan().SequenceEqual(mask)) throw Invalid();
                    var native = f.Call(reference, codec.Write(input), f.Invoke(codec.Write(result[1]), "bool"),
                        f.Own(Api.PyFloat_FromDouble(2)));
                    if (Frame.Int64(f.Invoke(torch, "equal", native, codec.Write(result[0]))) != 1) throw Invalid();
                }
                if (Frame.Int64(f.Invoke(torch, "equal", before, f.Invoke(generator, "get_state"))) != 1) throw Invalid();
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{AtenOperations.FusedDropout} destinations={destinations} ({error.GetType().Name})");
            }
        }
    }

    private static InvalidDataException Invalid() => new("Incorrect Philox mask, counter or dropout result.");
}
