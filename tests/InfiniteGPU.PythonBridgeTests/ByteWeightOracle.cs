using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ByteWeightOracle
{
    private const int M = 4, K = 67, N = 19, Zero = -5;
    private const float Scale = .125f;
    private const string Pack = "fbgemm_pack_quantized_matrix", Linear = "fbgemm_linear_int8_weight";
    private const string Activation = "fbgemm_linear_int8_weight_fp32_activation";

    private static FxTensor F(int[] dimensions, float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor[] Inputs(bool batched)
    {
        float[] x = [.. Enumerable.Range(0, M * K).Select(i => (i % 37 - 18) * .125f)];
        x[0] = -12;
        x[M * K - 1] = 19.875f;
        sbyte[] w = [.. Enumerable.Range(0, N * K).Select(i => (sbyte)((i * 13 + 19) % 119 - 60))];
        int[] offsets = new int[N];
        for (int col = 0; col < N; ++col)
            for (int i = 0; i < K; ++i) offsets[col] += w[col * K + i] - Zero;
        return [F(batched ? [2, M / 2, K] : [M, K], x),
            new(FxElementType.Int8, [N, K], MemoryMarshal.AsBytes(w.AsSpan()).ToArray()),
            new(FxElementType.Int32, [N], MemoryMarshal.AsBytes(offsets.AsSpan()).ToArray()),
            F([N], [.. Enumerable.Range(0, N).Select(i => i * .5f)])];
    }

    private static FxRegion Pair(string name, bool shape)
    {
        AtenArguments settings = shape ? new(new AtenInteger("K", K), new AtenInteger("N", N)) : new();
        var parameters = new AtenArguments(new AtenNumber("weight_scale", Scale), new AtenInteger("weight_zero_point", Zero));
        return new(0, 4,
            [new(FxOp.Aten, 1, Call: new(Pack, shape ? "KN" : "", [1], settings)),
             new(FxOp.Aten, 0, Call: new(name, "", [0, 1, 4, 2, 3], parameters))], [5]);
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        string name = schema.Name == Pack ? Linear : schema.Name;
        var graph = Pair(name, schema.Overload == "KN");
        var input = Inputs(name == Activation);
        var binding = FxBinding.ForExecution(graph, input, 1 << 20, false, default);
        if (binding.Program.Steps.Length != 1 || binding.Program.Steps[0].Contract?.Schema?.Name != name ||
            binding.Program.Steps[0].Operation is not MatrixRoutine { Function: MatrixFunction.DynamicInt8 })
            throw new InvalidDataException("A packed object escaped the private pair.");
        var result = new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, input, default).Single();
        var values = MemoryMarshal.Cast<byte, float>(result.Data);
        var x = MemoryMarshal.Cast<byte, float>(input[0].Data);
        var w = MemoryMarshal.Cast<byte, sbyte>(input[1].Data);
        for (int row = 0; row < M; ++row)
            for (int col = 0; col < N; ++col)
            {
                // Both extrema and the interior activation samples are exact
                // multiples of 1/8 spanning all 255 quantization intervals.
                double sum = col * .5;
                for (int j = 0; j < K; ++j)
                    sum += x[row * K + j] * (w[col * K + j] - Zero) * Scale;
                Check(values[row * N + col], (float)sum);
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
        int count = 0, composed = 0;
        foreach (var name in new[] { Linear, Activation })
            foreach (bool shape in new[] { false, true })
            {
                var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
                var module = f.Invoke(f.Import("types"), "SimpleNamespace");
                Frame.Set(module, "graph", graph);
                var input = Inputs(name == Activation);
                if (shape)
                {
                    var values = MemoryMarshal.Cast<byte, float>(input[0].Data);
                    for (int i = 0; i < values.Length; ++i)
                        values[i] = MathF.Sin(.071f * i) * 3.2f + .44f;
                }
                var pack = f.Attr(f.Attr(aten, Pack), shape ? "KN" : "default");
                var linear = f.Attr(f.Attr(aten, name), "default");

                nint Evaluate(nint[] args, bool symbolic)
                {
                    nint Invoke(nint op, params nint[] ports) => symbolic
                        ? f.Invoke(graph, "call_function", op, f.Tuple(ports)) : f.Call(op, ports);
                    nint[] packArgs = shape ? [args[1], f.Integer(K), f.Integer(N)] : [args[1]];
                    var packed = symbolic ? Invoke(pack, packArgs) : HalfWeightOracle.PackReference(f, pack, packArgs);
                    if (packed == 0)
                    {
                        ++composed;
                        // PyTorch selects the activation range. Recompose the integer
                        // dot product and zero-point corrections with tensor operators.
                        var q = f.Invoke(aten, "quantize_per_tensor_dynamic", args[0], f.Attr(torch, "quint8"), f.Boolean(false));
                        var x = f.Invoke(f.Invoke(q, "int_repr"), "float");
                        var w = f.Invoke(f.Invoke(args[1], "float"), "t");
                        var dot = f.Invoke(torch, "matmul", x, w);
                        var rows = f.Invoke(x, "sum", f.Integer(-1), f.Boolean(true));
                        var cols = f.Invoke(args[2], "mul", f.Invoke(q, "q_zero_point"));
                        var corrected = f.Invoke(f.Invoke(dot, "sub", cols), "sub", f.Invoke(rows, "mul", f.Integer(Zero)));
                        var scaled = f.Invoke(corrected, "mul", f.Invoke(q, "q_scale"));
                        return f.Invoke(f.Invoke(scaled, "mul", f.Own(Api.PyFloat_FromDouble(Scale))), "add", args[3]);
                    }
                    return Invoke(linear, args[0], args[1], packed, args[2], f.Own(Api.PyFloat_FromDouble(Scale)),
                        f.Integer(Zero), args[3]);
                }

                nint output = Evaluate([.. input.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i)))], true);
                f.Invoke(graph, "output", f.Tuple([output]));
                var program = compiler.Read(f, count, module).Region;
                if (program.Steps.Count != 2) throw new InvalidDataException("Incomplete packing sequence.");
                var result = executor.Execute(program, input, default).Single();
                int budget = 1 << 20;
                var native = input.Select(codec.Write).ToArray();
                var expected = codec.Read(Evaluate(native, false), ref budget);
                if (result.Type != expected.Type || !result.Shape.AsSpan().SequenceEqual(expected.Shape) ||
                    !input[1].Data.AsSpan().SequenceEqual(codec.Read(native[1], ref budget).Data))
                    throw new InvalidDataException("Incorrect int8 result layout or changed input weights.");
                var actual = MemoryMarshal.Cast<byte, float>(result.Data);
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                for (int i = 0; i < actual.Length; ++i) Check(actual[i], reference[i]);
                count++;
            }
        Console.Error.WriteLine($"PASS {count} int8 linear calls, {count * M * N} FP32 results. Direct FBGEMM {count - composed}, composed PyTorch quantization + dot + offsets {composed}.");
    }

    private static void Check(float actual, float expected)
    {
        if (!float.IsFinite(actual) || !float.IsFinite(expected) ||
            MathF.Abs(actual - expected) > 2e-6f + 2e-6f * MathF.Abs(expected))
            throw new InvalidDataException($"Int8 product differs from the native reference ({actual}, {expected}).");
    }
}
