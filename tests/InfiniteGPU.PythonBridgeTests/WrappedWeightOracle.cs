using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class WrappedWeightOracle
{
    private const int M = 4, K = 67, N = 17;
    private const string Pack = "_wrapped_linear_prepack", Linear = "_wrapped_quantized_linear_prepacked";
    private const float Sx = .125f, Sw = .25f, Sy = .5f;
    private const int Zx = 122, Zw = -3, Zy = 97;

    private static FxTensor[] Inputs(bool batched)
    {
        static FxTensor Float(int[] axes, params float[] values) =>
            new(FxElementType.Float32, axes, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static FxTensor Index(long n) => new(FxElementType.Int64, [], BitConverter.GetBytes(n));
        float[] data = [.. Enumerable.Range(0, M * K).Select(i => ((i * 11) % 17 - 8) * .0625f)];
        data[0] = -70;
        data[K] = 90;
        return [Float(batched ? [2, M / 2, K] : [M, K], data), Float([], Sx), Index(Zx),
            Float([N, K], [.. Enumerable.Range(0, N * K).Select(i => ((i * 13) % 39 - 20) * .125f)]),
            Float([], Sw), Index(Zw), Float([N], [.. Enumerable.Range(0, N).Select(i => (i - 7) * .25f)]),
            Float([], Sy), Index(Zy)];
    }

    private static FxRegion Pair => new(0, 9,
        [new(FxOp.Aten, 3, Call: new(Pack, "", [3, 4, 5, 6], new())),
         new(FxOp.Aten, 0, Call: new(Linear, "", [0, 1, 2, 9, 7, 8], new(new AtenInteger("out_channel", N))))], [10]);

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool batch = schema.Name == Linear;
        var inputs = Inputs(batch);
        var binding = FxBinding.ForExecution(Pair, inputs, 1 << 20, false, default);
        if (binding.Program.Steps.Length != 1 || binding.Program.Steps[0].Contract?.Schema?.Name != Linear ||
            binding.Program.Steps[0].Operation is not MatrixRoutine { Function: MatrixFunction.WrappedInt8 })
            throw new InvalidDataException("The private packed object escaped the pair.");
        var actual = new FxRegionExecutor(runtime, default, 1 << 20).Execute(Pair, inputs, default).Single();
        var output = MemoryMarshal.Cast<byte, float>(actual.Data);
        var x = MemoryMarshal.Cast<byte, float>(inputs[0].Data);
        var w = MemoryMarshal.Cast<byte, float>(inputs[3].Data);
        var b = MemoryMarshal.Cast<byte, float>(inputs[6].Data);
        for (int i = 0; i < M; ++i)
            for (int c = 0; c < N; ++c)
            {
                double value = b[c];
                for (int j = 0; j < K; ++j)
                {
                    double a = Math.Clamp(Math.Round(x[i * K + j] / Sx), -Zx, 255 - Zx);
                    double t = Math.Clamp(Math.Round(w[c * K + j] / Sw), -128 - Zw, 127 - Zw);
                    value += a * t * (Sx * Sw);
                }
                double expected = Math.Clamp(Math.Round(value / Sy), -Zy, 255 - Zy) * Sy;
                if (expected != output[i * N + c]) throw new InvalidDataException("Invalid affine output bin.");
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
        var pack = f.Attr(f.Attr(aten, Pack), "default");
        var product = f.Attr(f.Attr(aten, Linear), "default");
        var compiler = new FxCompiler(f, torch);
        var codec = new Tensors(f, torch);
        int composed = 0;
        for (int trial = 0; trial < 2; ++trial)
        {
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var input = Inputs(trial == 1);
            var p = input.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i))).ToArray();
            var handle = f.Invoke(graph, "call_function", pack, f.Tuple([p[3], p[4], p[5], p[6]]));
            var y = f.Invoke(graph, "call_function", product, f.Tuple([p[0], p[1], p[2], handle, p[7], p[8], f.Integer(N)]));
            f.Invoke(graph, "output", f.Tuple([y]));
            var program = compiler.Read(f, trial, module).Region;
            if (program.Steps.Count != 2) throw new InvalidDataException("Lost a linear wrapper.");
            var result = executor.Execute(program, input, default).Single();
            var native = input.Select(codec.Write).ToArray();
            var packed = HalfWeightOracle.PackReference(f, pack, native[3], native[4], native[5], native[6]);
            nint expected;
            if (packed != 0)
                expected = f.Call(product, native[0], native[1], native[2], packed, native[7], native[8], f.Integer(N));
            else
            {
                ++composed;
                nint Q(nint tensor, int config, string kind)
                {
                    var q = f.Invoke(aten, "quantize_per_tensor", tensor, native[config], native[config + 1], f.Attr(torch, kind));
                    return f.Invoke(q, "dequantize");
                }
                var affine = f.Invoke(aten, "linear", Q(native[0], 1, "quint8"), Q(native[3], 4, "qint8"), native[6]);
                expected = Q(affine, 7, "quint8");
            }
            int budget = 1 << 20;
            var reference = codec.Read(expected, ref budget);
            if (reference.Type != result.Type || !result.Shape.AsSpan().SequenceEqual(reference.Shape) ||
                !result.Data.AsSpan().SequenceEqual(reference.Data))
                throw new InvalidDataException("The affine projection differs from PyTorch.");
        }
        Console.Error.WriteLine($"PASS {2 * M * N} wrapped linear outputs. Direct {2 - composed}, composed PyTorch affine {composed}.");
    }
}

