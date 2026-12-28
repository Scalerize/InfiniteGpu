using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AttentionWeightOracle
{
    internal const int Count = 12;
    internal const string Name = "_scaled_dot_product_attention_math";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        FxAtenCall call = new(Name, "", [0, 1, 2], new());
        FxRegion region = new(0, 3, [new(FxOp.Aten, 0, Call: call),
            new(FxOp.Aten, 0, Call: call with { Output = 1 })], [3, 4]);
        FxTensor[] inputs = [Data([1, 1, 1, 2], [0, 0]), Data([1, 1, 2, 2], [1, 0, 4, 2]),
            Data([1, 1, 2, 1], [1, 5])];
        var binding = FxBinding.ForExecution(region, inputs, 4096, false, default);
        if (!binding.Program.IsPairedAttention(1) ||
            binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("A paired attention lost its source identity.");
        var result = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default);
        if (result.Count != 2 || !result[0].Data.SequenceEqual(BitConverter.GetBytes(3f)) ||
            !result[1].Data.SequenceEqual(Data([2], [.5f, .5f]).Data))
            throw new InvalidDataException("Incorrect attention weights.");
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, values = 0;
        float error = 0;
        foreach (bool grouped in new[] { false, true })
        foreach (int mode in new[] { 0, 1, 2 })
        foreach (bool explicitScale in new[] { false, true })
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            int keys = explicitScale ? 2 : 5, queries = 3, shared = grouped ? 2 : 4;
            List<FxTensor> inputs =
            [
                Values([2, 4, queries, 4], 1),
                Values([2, shared, keys, 4], 2),
                Values([2, shared, keys, 3], 3)
            ];
            if (mode == 2)
            {
                int[] mask = grouped ? [2, 4, queries, keys] : [queries, keys];
                int size = mask.Aggregate(1, (a, b) => a * b);
                inputs.Add(Data(mask, [.. Enumerable.Range(0, size).Select(i =>
                    i / keys % queries == 1 ? float.NegativeInfinity : i % 3 * -.5f)]));
            }
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var target = f.Attr(f.Attr(aten, Name), "default");
            var kwargs = f.Own(Api.PyDict_New());
            if (Api.PyDict_SetItemString(kwargs, "is_causal", f.Boolean(mode == 1)) != 0 ||
                Api.PyDict_SetItemString(kwargs, "enable_gqa", f.Boolean(grouped)) != 0 ||
                explicitScale && Api.PyDict_SetItemString(kwargs, "scale",
                    f.Invoke(f.Import("builtins"), "float", f.String("0.125"))) != 0) throw Frame.Failed();
            var node = f.Invoke(graph, "call_function", target, f.Tuple(nodes), kwargs);
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", f.Tuple([Port(0), Port(-1)]));
            var plan = compiler.Read(f, calls, module);
            var bound = FxBinding.ForExecution(plan.Region, inputs, 1 << 20, false, default);
            if (!plan.TupleResult || !bound.Program.IsPairedAttention(1) ||
                bound.Program.Steps.Any(s => s.Contract?.Schema?.Name != Name))
                throw new InvalidDataException("Incorrect FX attention projection.");
            var native = f.Own(Api.PyObject_Call(target, f.Tuple([.. inputs.Select(codec.Write)]), kwargs));
            var actual = executor.Execute(plan.Region, inputs, default);
            if (actual.Count != 2 || Frame.Count(native) != 2) throw new InvalidDataException("Missing attention output.");
            int budget = 1 << 20;
            for (int port = 0; port < 2; ++port)
            {
                var expected = codec.Read(f.Invoke(f.Item(native, port), "contiguous"), ref budget);
                if (expected.Type != actual[port].Type || !expected.Shape.SequenceEqual(actual[port].Shape))
                    throw new InvalidDataException("Incorrect attention projection shape.");
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var result = MemoryMarshal.Cast<byte, float>(actual[port].Data);
                for (int i = 0; i < reference.Length; i++)
                {
                    error = Math.Max(error, Math.Abs(reference[i] - result[i]));
                    if (!(error <= 5e-6f))
                        throw new InvalidDataException($"Attention case {calls}, output {port}, element {i}: " +
                            $"expected {reference[i]:R}, received {result[i]:R}.");
                }
                values += result.Length;
            }
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing attention weight case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC attention pairs, {values} context and weight values, " +
            $"maximum error {error:R} against PyTorch.");
    }

    private static FxTensor Values(int[] shape, int seed) => Data(shape,
        [.. Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b)).Select(i => ((i * seed + 3) % 7 - 3) * .5f)]);

    private static FxTensor Data(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
