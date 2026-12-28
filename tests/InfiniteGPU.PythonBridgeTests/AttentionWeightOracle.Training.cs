using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AttentionWeightOracle
{
    internal const string Context = "_scaled_dot_product_flash_attention_for_cpu";
    internal const string Gradient = Context + "_backward";
    internal const int TrainingCalls = 16;

    internal static void ExerciseTraining(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool backward = schema.Name == Gradient;
        var q = Data([1, 1, 1, 2], [0, 0]);
        var k = Data([1, 1, 2, 2], [0, 0, 0, 0]);
        var v = Data([1, 1, 2, 2], [2, 0, 4, 2]);
        var du = Data([1, 1, 1, 2], [1, 1]);
        var y = Data([1, 1, 1, 2], [3, 1]);
        var rows = Data([1, 1, 1], [MathF.Log(2)]);
        FxTensor[] inputs = backward ? [du, q, k, v, y, rows] : [q, k, v];
        FxTensor[] expected = backward ? [q, k, Data([1, 1, 2, 2], [.5f, .5f, .5f, .5f])] : [y, rows];
        var args = new AtenArguments(new AtenNumber("dropout_p", 0), new AtenFlag("is_causal", false));
        var step = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, "", [.. Enumerable.Range(0, inputs.Length)], args));
        var region = new FxRegion(0, inputs.Length, step.TupleResults()!, [.. Enumerable.Range(inputs.Length, expected.Length)]);
        var actual = new FxRegionExecutor(runtime, default, 1 << 20).Execute(region, inputs, default);
        if (actual.Count != expected.Length) throw new InvalidDataException("Missing attention results.");
        for (int i = 0; i < expected.Length; ++i) _ = Compare(expected[i], actual[i]);
    }

    internal static void CompareTraining(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        nint torch = scope.Import("torch");
        nint aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, elements = 0;
        float maxError = 0;
        foreach (bool explicitScale in new[] { false, true })
        foreach (int mode in new[] { 0, 1, 2, 3 })
        {
            int keys = explicitScale ? 2 : 5;
            const int queries = 3;
            var query = Values([2, 2, queries, 4], 1);
            var key = Values([2, 2, keys, 4], 2);
            var value = Values([2, 2, keys, 4], 3);
            var seed = Values([2, 2, queries, 4], 5);
            FxTensor? mask = null;
            if (mode >= 2)
            {
                int[] dims = mode == 2 ? [queries, keys] : [2, 2, queries, keys];
                int length = dims.Aggregate(1, (a, b) => a * b);
                mask = Data(dims, [.. Enumerable.Range(0, length).Select(i =>
                    (i / keys) % queries == 1 ? float.NegativeInfinity : i % 3 * -.5f)]);
            }

            var context = Execute(Context, [query, key, value], 2);
            _ = Execute(Gradient, [seed, query, key, value, context[0], context[1]], 3);

            FxTensor[] Execute(string name, List<FxTensor> inputs, int ports)
            {
                using var f = new Frame();
                var codec = new Tensors(f, torch);
                nint graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
                nint module = f.Invoke(f.Import("types"), "SimpleNamespace");
                Frame.Set(module, "graph", graph);
                int operands = inputs.Count;
                if (mask != null) inputs.Add(mask);
                var symbols = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
                var target = f.Attr(f.Attr(aten, name), "default");
                nint kwargs = f.Own(Api.PyDict_New());
                Set("dropout_p", f.Invoke(f.Import("builtins"), "float", f.String("0")));
                Set("is_causal", f.Boolean(mode == 1));
                if (explicitScale) Set("scale", f.Invoke(f.Import("builtins"), "float", f.String("0.125")));
                if (mask != null) Set("attn_mask", symbols[^1]);
                var symbolic = f.Invoke(graph, "call_function", target, f.Tuple(symbols.AsSpan(0, operands)), kwargs);
                var get = f.Attr(f.Import("operator"), "getitem");
                nint Projection(int port) => f.Invoke(graph, "call_function", get, f.Tuple([symbolic, f.Integer(port)]));
                f.Invoke(graph, "output", f.Tuple([.. Enumerable.Range(0, ports).Select(Projection)]));
                var plan = compiler.Read(f, calls, module);
                var binding = FxBinding.ForExecution(plan.Region, inputs, 1 << 20, false, default);
                if (!plan.TupleResult || binding.Program.Steps.Length != ports ||
                    binding.Program.Steps.Any(s => s.Contract?.Schema?.Name != name) ||
                    !binding.Program.SharesAttentionResult(ports - 1))
                    throw new InvalidDataException("Attention projections were not fused.");
                if (mask != null) Set("attn_mask", codec.Write(mask));
                var native = f.Own(Api.PyObject_Call(target,
                    f.Tuple([.. inputs.Take(operands).Select(codec.Write)]), kwargs));
                var actual = executor.Execute(plan.Region, inputs, default);
                binding.ValidateOutputs(actual);
                var restored = binding.ForInterpreter(actual);
                if (Frame.Count(native) != ports || actual.Count != ports)
                    throw new InvalidDataException("Missing attention ports.");
                int budget = 1 << 20;
                FxTensor[] expected = new FxTensor[ports];
                for (int i = 0; i < ports; ++i)
                {
                    var item = f.Item(native, i);
                    expected[i] = codec.Read(f.Invoke(item, "contiguous"), ref budget);
                    var memory = codec.Write(restored[i]);
                    var shape = f.Invoke(item, "stride");
                    var layout = f.Invoke(memory, "stride");
                    for (int j = 0; j < expected[i].Shape.Length; ++j)
                        if (Frame.Int64(f.Item(shape, j)) != Frame.Int64(f.Item(layout, j)))
                            throw new InvalidDataException($"Attention stride mismatch at {name} port {i}.");
                    var result = codec.Read(f.Invoke(memory, "contiguous"), ref budget);
                    maxError = Math.Max(maxError, Compare(expected[i], result));
                    elements += result.Data.Length / sizeof(float);
                }
                ++calls;
                return expected;

                void Set(string keyName, nint argument)
                {
                    if (Api.PyDict_SetItemString(kwargs, keyName, argument) != 0) throw Frame.Failed();
                }
            }
        }
        if (calls != TrainingCalls) throw new InvalidDataException("Incomplete attention validation.");
        Console.Error.WriteLine($"PASS {calls} ATen CPU attention calls, {elements} values and native strides, max error {maxError:R}.");
    }

    private static float Compare(FxTensor expected, FxTensor actual)
    {
        if (actual.Type != FxElementType.Float32 || !actual.Shape.AsSpan().SequenceEqual(expected.Shape) ||
            actual.Data.Length != expected.Data.Length) throw new InvalidDataException("Attention metadata mismatch.");
        var oracle = MemoryMarshal.Cast<byte, float>(expected.Data);
        var values = MemoryMarshal.Cast<byte, float>(actual.Data);
        float error = 0;
        for (int i = 0; i < values.Length; ++i)
        {
            error = Math.Max(error, Math.Abs(oracle[i] - values[i]));
            if (!(error <= 5e-6f))
                throw new InvalidDataException($"Attention mismatch at {i}: expected {oracle[i]:R}, received {values[i]:R}.");
        }
        return error;
    }
}
