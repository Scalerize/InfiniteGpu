using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class HalfWeightOracle
{
    private const int M = 4, K = 16, N = 19;
    internal const int PositionalDestinations = 2;
    private const string Pack = "fbgemm_pack_gemm_matrix_fp16", Linear = "fbgemm_linear_fp16_weight";
    private const string Activation = "fbgemm_linear_fp16_weight_fp32_activation";

    private static FxTensor F(int[] dimensions, float[] values) =>
        new(FxElementType.Float32, dimensions, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor[] Inputs(bool bias)
    {
        float[] x = [.. Enumerable.Range(0, M * K).Select(i => (i % 7 - 3) * .125f)];
        float[] w = [.. Enumerable.Range(0, N * K).Select(i => (i % 13 - 5) * .17f)];
        w[0] = 90000;
        w[2 * K] = -80001;
        FxTensor[] input = [F(bias ? [M, K] : [2, M / 2, K], x), F([N, K], w)];
        return bias ? [.. input, F([N], [.. Enumerable.Range(0, N).Select(i => i * .5f)])] : input;
    }

    private static FxRegion Pair(string name, bool written, bool bias)
    {
        static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
        int n = bias ? 3 : 2;
        var steps = new List<FxStep>();
        if (written) steps.Add(new(FxOp.Aten, 0,
            Call: new("new_zeros", "", [0], new(new AtenIntegers("size", bias ? [M, N] : [2, M / 2, N])))));
        steps.Add(Clone(1));
        int handle = n + steps.Count;
        steps.Add(new(FxOp.Aten, handle - 1, Call: new(Pack, "", [handle - 1], new())));
        var operands = new List<int> { 0, handle };
        if (bias) operands.Add(2);
        if (written) operands.Add(n);
        steps.Add(new(FxOp.Aten, 0, Call: new(name, written ? "out" : "", operands.ToArray(), new())));
        if (written) steps.Add(Clone(handle + 1));
        return new(0, n, steps, [n + steps.Count - 1]);
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool written = schema.WritesState;
        string name = schema.Name == Pack ? Linear : schema.Name;
        bool bias = name != Activation;
        var graph = Pair(name, written, bias);
        var input = Inputs(bias);
        var binding = FxBinding.ForExecution(graph, input, 1 << 20, false, default);
        if (binding.Program.Steps.Length != (written ? 2 : 1) ||
            binding.Program.Steps[0].Contract?.Schema?.Name != name ||
            binding.Program.Steps[0].Operation is not MatrixRoutine { Function: MatrixFunction.WeightFp16 })
            throw new InvalidDataException("A packed FP16 object or its source clone escaped the local pair.");
        var result = new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, input, default).Single();
        var values = MemoryMarshal.Cast<byte, float>(result.Data);
        var x = MemoryMarshal.Cast<byte, float>(input[0].Data);
        var w = MemoryMarshal.Cast<byte, float>(input[1].Data);
        for (int row = 0; row < M; ++row)
            for (int col = 0; col < N; ++col)
            {
                double sum = bias ? col * .5 : 0;
                for (int j = 0; j < K; ++j)
                {
                    var half = (Half)Math.Clamp(w[col * K + j], -65504f, 65504f);
                    sum += x[row * K + j] * (double)half;
                }
                Check(values[row * N + col], (float)sum);
            }
        if (!Inputs(bias)[1].Data.SequenceEqual(input[1].Data))
            throw new InvalidDataException("Original weights were modified.");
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
        var clone = f.Attr(f.Attr(aten, "clone"), "default");
        var zeros = f.Attr(f.Attr(aten, "new_zeros"), "default");
        var none = f.Attr(f.Import("builtins"), "None");
        int count = 0, composed = 0;
        foreach (var name in new[] { Linear, Activation })
            foreach (bool written in new[] { false, true })
            {
                bool bias = name != Activation;
                var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
                var module = f.Invoke(f.Import("types"), "SimpleNamespace");
                Frame.Set(module, "graph", graph);
                var input = Inputs(bias);
                var linear = f.Attr(f.Attr(aten, name), written ? "out" : "default");

                nint Evaluate(nint[] args, bool symbolic)
                {
                    nint Invoke(nint op, params nint[] ports) => symbolic
                        ? f.Invoke(graph, "call_function", op, f.Tuple(ports)) : f.Call(op, ports);
                    var destination = written ? Invoke(zeros, args[0], f.Tuple(bias ? [f.Integer(M), f.Integer(N)] : [f.Integer(2), f.Integer(M / 2), f.Integer(N)])) : 0;
                    var weight = Invoke(clone, args[1]);
                    var packed = symbolic ? Invoke(pack, weight) : PackReference(f, pack, weight);
                    if (packed == 0)
                    {
                        // The CPU-only image can omit the deprecated FBGEMM packer.
                        // Keep the saturation and both conversion steps observable.
                        ++composed;
                        var saturated = f.Invoke(weight, "clamp", f.Integer(-65504), f.Integer(65504));
                        var converted = f.Invoke(f.Invoke(saturated, "half"), "float");
                        var projection = f.Invoke(aten, "linear", args[0], converted, bias ? args[2] : none);
                        return written ? Invoke(clone, f.Invoke(destination, "copy_", projection)) : projection;
                    }
                    var y = written ? Invoke(linear, args[0], packed, bias ? args[2] : none, destination)
                        : Invoke(linear, args[0], packed, bias ? args[2] : none);
                    if (written && !symbolic && Frame.Int64(f.Invoke(destination, "is_set_to", y)) != 1)
                        throw new InvalidDataException("Native destination was not honored.");
                    return written ? Invoke(clone, y) : y;
                }

                nint output = Evaluate([.. input.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i)))], true);
                f.Invoke(graph, "output", f.Tuple([output]));
                var program = compiler.Read(f, count, module).Region;
                if (program.Steps.Count != Pair(name, written, bias).Steps.Count)
                    throw new InvalidDataException("Incomplete packing sequence.");
                var result = executor.Execute(program, input, default).Single();
                int budget = 1 << 20;
                var native = input.Select(codec.Write).ToArray();
                var expected = codec.Read(Evaluate(native, false), ref budget);
                if (result.Type != expected.Type || !result.Shape.AsSpan().SequenceEqual(expected.Shape) ||
                    !input[1].Data.AsSpan().SequenceEqual(codec.Read(native[1], ref budget).Data))
                    throw new InvalidDataException("Incorrect FP16 result layout or changed input weights.");
                var actual = MemoryMarshal.Cast<byte, float>(result.Data);
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                for (int i = 0; i < actual.Length; ++i) Check(actual[i], reference[i]);
                count++;
            }
        Console.Error.WriteLine($"PASS {count} FP16 linear calls, {count * M * N} FP32 results. Direct FBGEMM {count - composed}, composed PyTorch clamp + half + float + linear {composed}.");
    }

    internal static nint PackReference(Frame f, nint pack, params nint[] operands)
    {
        var result = Api.PyObject_Call(pack, f.Tuple(operands), 0);
        if (result != 0) return f.Own(result);
        var error = f.Own(Api.PyErr_GetRaisedException());
        var builtins = f.Import("builtins");
        if (Frame.Int64(f.Call(f.Attr(builtins, "isinstance"), error, f.Attr(builtins, "RuntimeError"))) != 1 ||
            Frame.Text(f.Call(f.Attr(builtins, "str"), error), 1024) !=
            "This PyTorch installation was not built with FBGEMM operators")
            throw new InvalidDataException("A native weight packer failed unexpectedly.");
        return 0;
    }

    private static void Check(float actual, float expected)
    {
        if (!float.IsFinite(actual) || !float.IsFinite(expected) ||
            MathF.Abs(actual - expected) > 2e-6f + 2e-6f * MathF.Abs(expected))
            throw new InvalidDataException("FP16 product outside numeric tolerance.");
    }
}
