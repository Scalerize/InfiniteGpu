using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class NibbleProductOracle
{
    internal const int Count = 4;
    private const int M = 2, N = 16, Limit = 1 << 20;
    private const string Pack = "_convert_weight_to_int4pack", Product = "_weight_int4pack_mm";

    private static FxTensor F(int[] dimensions, float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor[] Inputs(int size)
    {
        int k = size * 2;
        return [F([M, k], [.. Enumerable.Range(0, M * k).Select(i => (float)(i % 5 - 2))]),
            new(FxElementType.UInt8, [N, k / 2], [.. Enumerable.Range(0, N * k / 2).Select(i => (byte)((i * 13 + 19) & 255))]),
            F([2, N, 2], [.. Enumerable.Range(0, 4 * N).Select(i => (i % 2 == 0 ? i % 7 + 1 : i % 5 - 2) * .125f)])];
    }

    private static void Compare(FxTensor item, FxTensor[] inputs, int size)
    {
        int k = size * 2;
        var rows = MemoryMarshal.Cast<byte, float>(inputs[0].Data);
        var codes = inputs[1].Data;
        var settings = MemoryMarshal.Cast<byte, float>(inputs[2].Data);
        var values = MemoryMarshal.Cast<byte, float>(item.Data);
        if (item.Type != FxElementType.Float32 || item.Shape is not [M, N]) throw new InvalidDataException();
        for (int i = 0; i < M; ++i)
            for (int j = 0; j < N; ++j)
            {
                double sum = 0;
                for (int p = 0; p < k; ++p)
                {
                    int w = codes[(j * k + p) / 2];
                    int code = p % 2 == 0 ? w / 16 : w % 16;
                    int slot = (p / size * N + j) * 2;
                    sum += rows[i * k + p] * ((code - 8) * settings[slot] + settings[slot + 1]);
                }
                if (values[i * N + j] != sum) throw new InvalidDataException("Reordered or rescaled 4-bit values.");
            }
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        int group = schema.Name == Product ? 128 : 32;
        var input = Inputs(group);
        var graph = new FxRegion(0, 3, [
            new(FxOp.Aten, 1, Call: new(Pack, "", [1], new(new AtenInteger("innerKTiles", 2)))),
            new(FxOp.Aten, 0, Call: new(Product, "", [0, 3, 2], new(new AtenInteger("qGroupSize", group))))
        ], [4]);
        var binding = FxBinding.ForExecution(graph, input, Limit, false, default);
        if (binding.Program.Steps.Length != 1 || binding.Program.Steps[0].Contract?.Schema?.Name != Product ||
            binding.Program.Steps[0].Operation is not MatrixRoutine { Function: MatrixFunction.WeightInt4 })
            throw new InvalidDataException("A hardware weight escaped the paired 4-bit product.");
        Compare(new FxRegionExecutor(runtime, default, Limit).Execute(graph, input, default).Single(), input, group);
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
        for (int i = 0; i < Count; ++i)
        {
            int group = 32 << i, k = group * 2;
            var input = Inputs(group);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var w = f.Invoke(graph, "placeholder", f.String("w"));
            var q = f.Invoke(graph, "placeholder", f.String("q"));
            var encoded = f.Invoke(graph, "call_function", pack, f.Tuple([w, f.Integer(Math.Min(8, 2 << i))]));
            var output = f.Invoke(graph, "call_function", product, f.Tuple([x, encoded, f.Integer(group), q]));
            f.Invoke(graph, "output", f.Tuple([output]));
            var program = compiler.Read(f, i, module).Region;
            if (program.Steps is not [{ Call.Name: Pack }, { Call.Name: Product }]) throw new InvalidDataException();
            var actual = executor.Execute(program, input, default).Single();
            Compare(actual, input, group);

            // Independent PyTorch CPU composition of the public ATen inputs.
            // Neither the opaque device pack nor an MPS implementation is executed.
            var pairs = codec.Write(input[1]);
            var high = f.Invoke(torch, "bitwise_right_shift", pairs, f.Integer(4));
            var low = f.Invoke(torch, "bitwise_and", pairs, f.Integer(15));
            var channels = f.Invoke(torch, "stack", f.Tuple([high, low]), f.Integer(-1));
            var rows = f.Invoke(channels, "reshape", f.Integer(N), f.Integer(2), f.Integer(group));
            var codes = f.Invoke(torch, "sub", f.Invoke(rows, "float"), f.Integer(8));
            var parameters = f.Invoke(codec.Write(input[2]), "transpose", f.Integer(0), f.Integer(1));
            nint Parameter(int slot) => f.Invoke(f.Invoke(parameters, "select", f.Integer(-1), f.Integer(slot)),
                "unsqueeze", f.Integer(-1));
            var weights = f.Invoke(torch, "add", f.Invoke(torch, "mul", codes, Parameter(0)), Parameter(1));
            var dense = f.Invoke(weights, "reshape", f.Integer(N), f.Integer(k));
            var reference = f.Invoke(torch, "mm", codec.Write(input[0]), f.Invoke(dense, "t"));
            int budget = Limit;
            Compare(codec.Read(reference, ref budget), input, group);
        }
        Console.Error.WriteLine("PASS 4 FP32 groups, logical int4 pack + product vs scalar and native PyTorch CPU composition.");
    }
}
