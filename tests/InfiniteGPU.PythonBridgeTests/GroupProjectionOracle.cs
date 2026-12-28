using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class GroupProjectionOracle
{
    internal const int Count = 27;
    internal const int GradientCalls = 14;
    internal const string Name = "native_group_norm";
    internal const string Backward = "native_group_norm_backward";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        bool reverse = schema.Name == Backward;
        int[] shape = [1, 2, 1];
        var x = Data(shape, 3, 1);
        var weight = Data([2], 2, -1);
        FxTensor[] inputs = reverse
            ? [Data(shape, 1, 2), x, Data([1, 1], 2), Data([1, 1], .5f), weight]
            : [x, weight, Data([2], 1, 1)];
        var args = new AtenArguments(new AtenInteger("N", 1), new AtenInteger("C", 2),
            new AtenInteger("HxW", 1), new AtenInteger("group", 1),
            reverse ? new AtenIntegers("output_mask", [1, 1, 1]) : new AtenNumber("eps", 3));
        var call = new FxAtenCall(schema.Name, "", [.. Enumerable.Range(0, inputs.Length)], args);
        var tuple = new FxStep(FxOp.Aten, 0, Call: call).TupleResults() ??
            throw new InvalidDataException("A grouped normalization call must return three projections.");
        FxRegion region = new(0, inputs.Length, tuple, [.. Enumerable.Range(inputs.Length, 3)]);
        var binding = FxBinding.ForExecution(region, inputs, 4096, false, default);
        if (!binding.Program.SharesNormalization(1) || !binding.Program.SharesNormalization(2) ||
            binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("A grouped normalization projection lost its source identity.");
        var result = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default);
        FxTensor[] expected = reverse
            ? [Data(shape, .75f, -.75f), Data([2], .5f, -1), Data([2], 1, 2)]
            : [Data(shape, 2, 1.5f), Data([1, 1], 2), Data([1, 1], .5f)];
        if (result.Count != 3 || result.Where((t, i) => !t.Data.SequenceEqual(expected[i].Data) ||
                !t.Shape.SequenceEqual(expected[i].Shape)).Any())
            throw new InvalidDataException("Incorrect grouped normalization output.");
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
        float maximum = 0;
        foreach (int[] shape in new int[][] { [2, 4, 3], [1, 4, 2, 3], [2, 4, 1, 2, 3] })
        foreach (int groups in new[] { 1, 2, 4 })
        foreach (int mode in new[] { 0, 1, 2 })
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var epsilon = f.Invoke(f.Import("builtins"), "float", f.String("0.125"));
            int spatial = shape.Skip(2).Aggregate(1, (n, d) => n * d);
            nint[] sizes = [f.Integer(shape[0]), f.Integer(4), f.Integer(spatial), f.Integer(groups)];
            var inputs = new[] { Values(shape, 1), Values([4], 3), Values([4], 7) };
            bool reverse = mode != 0;
            if (reverse)
            {
                var forward = f.Attr(f.Attr(aten, Name), "default");
                var stats = f.Call(forward, [.. inputs.Select(codec.Write), .. sizes, epsilon]);
                int budget = 1 << 20;
                var mean = codec.Read(f.Item(stats, 1), ref budget);
                var inverse = codec.Read(f.Item(stats, 2), ref budget);
                if (mode == 2)
                {
                    mean = Values(mean.Shape, 4);
                    inverse = Data(inverse.Shape, [.. Enumerable.Repeat(.5f, shape[0] * groups)]);
                }
                inputs = [Values(shape, 11), inputs[0], mean, inverse, inputs[1]];
            }
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            string operation = reverse ? Backward : Name;
            var target = f.Attr(f.Attr(aten, operation), "default");
            nint last = reverse ? f.Tuple([f.Boolean(true), f.Boolean(true), f.Boolean(true)]) : epsilon;
            nint Args(nint[] a) => f.Tuple([.. a, .. sizes, last]);
            var node = f.Invoke(graph, "call_function", target, Args(nodes));
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", f.Tuple([Port(0), Port(1), Port(-1)]));
            var plan = compiler.Read(f, calls, module);
            var bound = FxBinding.ForExecution(plan.Region, inputs, 1 << 20, false, default);
            if (!plan.TupleResult || !bound.Program.SharesNormalization(1) || !bound.Program.SharesNormalization(2) ||
                bound.Program.Steps.Any(s => s.Contract?.Schema?.Name != operation))
                throw new InvalidDataException("Incorrect FX grouped normalization projection.");
            var native = f.Own(Api.PyObject_Call(target, Args([.. inputs.Select(codec.Write)]), 0));
            var actual = executor.Execute(plan.Region, inputs, default);
            if (actual.Count != 3 || Frame.Count(native) != 3) throw new InvalidDataException("Missing normalization output.");
            int remaining = 1 << 20;
            for (int port = 0; port < 3; ++port)
            {
                var expected = codec.Read(f.Invoke(f.Item(native, port), "contiguous"), ref remaining);
                if (expected.Type != actual[port].Type || !expected.Shape.SequenceEqual(actual[port].Shape))
                    throw new InvalidDataException("Incorrect normalization projection shape.");
                var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
                var result = MemoryMarshal.Cast<byte, float>(actual[port].Data);
                for (int i = 0; i < reference.Length; ++i)
                {
                    float error = Math.Abs(reference[i] - result[i]);
                    if (!(error <= 5e-6f)) throw new InvalidDataException($"Group {calls}, output {port}, element {i}: " +
                        $"expected {reference[i]:R}, received {result[i]:R}.");
                    maximum = Math.Max(maximum, error);
                }
                values += result.Length;
            }
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing grouped normalization case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC group normalization triples, {values} values, maximum error {maximum:R} vs PyTorch.");
    }

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "group and instance normalization derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Overload == "" && schema.Name is "group_norm" or "instance_norm",
            Cases, gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool instance = schema.Name == "instance_norm";
        int[] dims = [2, 4, 2];
        float[] x = [.. Enumerable.Range(0, 16).Select(i => i % 2 == 0 ? 1f : -1f)];
        float[] weight = [1, 2, -1, .5f];
        float[] bias = [.25f, -.5f, .5f, 1];
        float[] expected = [.. x.Select((v, i) => v * .5f * weight[i / 2 % 4] + bias[i / 2 % 4])];
        foreach (int groups in new[] { 1, 2, 4 })
        foreach (bool functional in new[] { true, false })
        {
            if (instance && (groups != 4 || !functional)) continue;
            AtenArgument mode = instance ? new AtenFlag("use_input_stats", true) : new AtenInteger("num_groups", groups);
            yield return new([Data(dims, x), Data([4], weight), Data([4], bias)],
                new(mode, new AtenNumber("eps", 3)), expected, Functional: functional);
        }
    }

    private static FxTensor Values(int[] shape, int seed) => Data(shape,
        [.. Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b)).Select(i => ((i * seed + 3) % 17 - 8) * .0625f)]);

    private static FxTensor Data(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
