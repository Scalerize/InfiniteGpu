using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DynamicWeightOracle
{
    private const string Pack = "_dyn_quant_pack_4bit_weight", Product = "_dyn_quant_matmul_4bit";
    private const int Channels = 8, Rows = 4;
    private static FxTensor F(int[] dimensions, float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor[] Inputs(int k, int group, bool bias)
    {
        float[] x = new float[Rows * k];
        for (int i = 0; i < k; ++i)
        {
            x[i] = i == k - 1 ? 255 : (i * 13) & 127;
            x[i + k] = -x[i];
            x[i + 3 * k] = (i % 19 - 8) * .125f;
        }
        byte[] codes = [.. Enumerable.Range(0, Channels * k / 2).Select(i => (byte)((i * 37 + 3) & 255))];
        int groups = k / group;
        float[] scales = [.. Enumerable.Range(0, Channels * groups).Select(i => (i % 5 + 1) * .125f)];
        FxTensor[] result = [F([Rows, k], x), new(FxElementType.UInt8, [Channels, k / 2], codes),
            F(groups == 1 ? [Channels] : [Channels, groups], scales)];
        return bias ? [.. result, F([Channels], [.. Enumerable.Range(0, Channels).Select(i => .75f * i)])] : result;
    }

    private static FxRegion Program(int n, int k, int group)
    {
        var settings = new AtenArguments(new AtenInteger("block_size", group), new AtenInteger("in_features", k),
            new AtenInteger("out_features", Channels));
        return new(0, n, [
            new(FxOp.Aten, 1, Call: new(Pack, "", n == 4 ? [1, 2, 3] : [1, 2], settings)),
            new(FxOp.Aten, 0, Call: new(Product, "", [0, n], settings))
        ], [n + 1]);
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool grouped = schema.Name == Product;
        int k = grouped ? 96 : 68, block = grouped ? 32 : k;
        var inputs = Inputs(k, block, grouped);
        var graph = Program(inputs.Length, k, block);
        var binding = FxBinding.ForExecution(graph, inputs, 1 << 20, false, default);
        if (binding.Program.Steps.Length != 1 || binding.Program.Steps[0].Contract?.Schema?.Name != Product ||
            binding.Program.Steps[0].Operation is not MatrixRoutine { Function: MatrixFunction.DynamicInt4 })
            throw new InvalidDataException("Opaque weight storage survived compilation.");
        var result = new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, inputs, default).Single();
        var values = MemoryMarshal.Cast<byte, float>(result.Data);
        var a = MemoryMarshal.Cast<byte, float>(inputs[0].Data);
        var scales = MemoryMarshal.Cast<byte, float>(inputs[2].Data);
        // These rows have exactly representable unit activation scales or all
        // zeros. The fourth row exercises nonintegral quantization in PyTorch.
        for (int row = 0; row < 3; ++row)
            for (int column = 0; column < Channels; ++column)
            {
                float expected = grouped ? column * .75f : 0;
                for (int i = 0; i < k; ++i)
                {
                    byte code = inputs[1].Data[(column * k + i) / 2];
                    int weight = ((code >> ((i % 2) * 4)) & 15) - 8;
                    expected += a[row * k + i] * weight * scales[(column * k + i) / block];
                }
                if (values[row * Channels + column] != expected)
                    throw new InvalidDataException("Incorrect dynamic int4 product.");
            }
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(f, torch);
        var codec = new Tensors(f, torch);
        var pack = f.Attr(f.Attr(aten, Pack), "default");
        var product = f.Attr(f.Attr(aten, Product), "default");
        var none = f.Attr(f.Import("builtins"), "None");
        int count = 0;
        foreach (var (k, block, bias) in new[] { (68, 68, false), (96, 32, true) })
        {
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var input = Inputs(k, block, bias);
            nint Evaluate(nint[] args, bool symbolic)
            {
                nint Invoke(nint op, params nint[] ports) => symbolic
                    ? f.Invoke(graph, "call_function", op, f.Tuple(ports)) : f.Call(op, ports);
                nint[] sizes = [f.Integer(block), f.Integer(k), f.Integer(Channels)];
                nint packed = Invoke(pack, [args[1], args[2], bias ? args[3] : none, .. sizes]);
                return Invoke(product, [args[0], packed, .. sizes]);
            }
            nint output = Evaluate([.. input.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i)))], true);
            f.Invoke(graph, "output", f.Tuple([output]));
            var program = compiler.Read(f, count, module).Region;
            if (program.Steps is not [{ Call.Name: Pack }, { Call.Name: Product }])
                throw new InvalidDataException("A packed weight operator lost its identity.");
            var result = executor.Execute(program, input, default).Single();
            int budget = 1 << 20;
            var expected = codec.Read(Evaluate([.. input.Select(codec.Write)], false), ref budget);
            if (result.Type != expected.Type || !result.Shape.AsSpan().SequenceEqual(expected.Shape) ||
                !result.Data.AsSpan().SequenceEqual(expected.Data))
                throw new InvalidDataException("Dynamic 4-bit result diverged from CPU PyTorch.");
            count++;
        }
        Console.Error.WriteLine($"PASS {count} private int4 pack/product pairs, 64 exact FP32 values vs PyTorch CPU.");
    }
}
