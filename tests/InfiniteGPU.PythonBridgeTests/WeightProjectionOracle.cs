using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class WeightProjectionOracle
{
    internal const int Count = 42;
    internal const int GradientCalls = 4;
    internal const string Name = "_weight_norm";
    internal const string Pair = "_weight_norm_interface";
    internal const string Backward = "_weight_norm_interface_backward";
    internal const string Differentiable = "_weight_norm_differentiable_backward";
    internal const string Length = "norm_except_dim";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var v = Data([2, 2], 0, 2, 4, 0);
        var g = Data([2, 1], 1, -4);
        var norms = Data([2, 1], 2, 4);
        var result = Data([2, 2], 0, 1, -4, 0);
        FxTensor[] inputs = schema.Name switch
        {
            Name or Pair => [v, g],
            Length => [v],
            _ => [Data([2, 2], 1, 2, 3, 4), v, g, norms]
        };
        FxTensor[] expected = schema.Name switch
        {
            Name => [result],
            Pair => [result, norms],
            Length => [norms],
            _ => [Data([2, 2], .5f, 0, 0, -4), Data([2, 1], 2, 3)]
        };
        var args = new AtenArguments(new AtenInteger("dim", 0));
        var call = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, "", [.. Enumerable.Range(0, inputs.Length)], args));
        var steps = call.TupleResults() ?? [call];
        var region = new FxRegion(0, inputs.Length, steps, [.. Enumerable.Range(inputs.Length, expected.Length)]);
        Validate(region, inputs, schema);
        var values = new FxRegionExecutor(runtime, default, 4096).Execute(region, inputs, default);
        for (int i = 0; i < expected.Length; ++i)
            if (Compare(values[i], expected[i]) != 0) throw new InvalidDataException("Incorrect weight normalization.");
    }

    private static void Validate(FxRegion region, FxTensor[] inputs, LibrarySchema schema)
    {
        var bound = FxBinding.ForExecution(region, inputs, 1 << 20, false, default);
        if (bound.Program.SharesNormalization(1) != (schema.Outputs.Length == 2) ||
            bound.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
            throw new InvalidDataException("A weight normalization projection lost its source identity.");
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
        foreach (int[] shape in new int[][] { [2, 5], [2, 3, 4], [3, 4, 2, 2] })
        foreach (int axis in new[] { 0, shape.Length - 1 })
        foreach (var name in new[] { Name, Length, Pair, Backward, Differentiable })
        foreach (var replace in name is Backward or Differentiable ? new[] { false, true } : new[] { false })
        {
            using var f = new Frame();
            var schema = AtenOperations.Resolve(name, "")!;
            var codec = new Tensors(f, torch);
            int[] gainShape = [.. shape.Select((d, i) => i == axis ? d : 1)];
            var v = Pattern(shape, 7);
            var g = Pattern(gainShape, 5);
            var target = f.Attr(f.Attr(aten, name), "default");
            FxTensor[] inputs = name == Length ? [v] : [v, g];
            int remaining = 1 << 20;
            if (name is Backward or Differentiable)
            {
                var forward = f.Attr(f.Attr(aten, Pair), "default");
                var stats = f.Call(forward, codec.Write(v), codec.Write(g), f.Integer(axis));
                var length = replace ? Data(gainShape, [.. Enumerable.Repeat(1.25f, shape[axis])]) :
                    codec.Read(f.Item(stats, 1), ref remaining);
                inputs = [Pattern(shape, 11), v, g, length];
            }
            Console.Error.WriteLine($"Checking {name}, rank {shape.Length}, dim {axis}, changed lengths {replace}.");
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var nodes = inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            nint Args(nint[] a) => name == Length ? f.Tuple([a[0], f.Integer(2), f.Integer(axis)]) :
                f.Tuple([.. a, f.Integer(axis)]);
            var node = f.Invoke(graph, "call_function", target, Args(nodes));
            bool pair = schema.Outputs.Length == 2;
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", pair ? f.Tuple([Port(0), Port(-1)]) : node);
            var plan = compiler.Read(f, calls, module);
            Validate(plan.Region, inputs, schema);
            var native = f.Own(Api.PyObject_Call(target, Args([.. inputs.Select(codec.Write)]), 0));
            var actual = executor.Execute(plan.Region, inputs, default);
            if (plan.TupleResult != pair || actual.Count != schema.Outputs.Length ||
                pair && Frame.Count(native) != actual.Count) throw new InvalidDataException("Missing normalization output.");
            for (int port = 0; port < actual.Count; ++port)
            {
                var item = pair ? f.Item(native, port) : native;
                var expected = codec.Read(f.Invoke(item, "contiguous"), ref remaining);
                maximum = Math.Max(maximum, Compare(actual[port], expected));
                values += expected.Data.Length / sizeof(float);
            }
            ++calls;
        }
        if (calls != Count) throw new InvalidDataException("Missing weight normalization case.");
        Console.Error.WriteLine($"PASS {calls} FX/IPC weight normalization calls, {values} values, maximum error {maximum:R} vs PyTorch.");
    }

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "weight normalization derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Name == Name, _ => Cases(), gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases()
    {
        var v = Data([2, 2], 0, 2, 4, 0);
        yield return new([v, Data([2, 1], 1, -4)], new(), [0, 1, -4, 0]);
        yield return new([v, Data([1, 2], 1, -4)], new(new AtenInteger("dim", 1)), [0, -4, 1, 0]);
    }

    private static float Compare(FxTensor item, FxTensor reference)
    {
        if (item.Type != FxElementType.Float32 || reference.Type != item.Type ||
            !reference.Shape.SequenceEqual(item.Shape)) throw new InvalidDataException("Incorrect scaling result shape.");
        var expected = MemoryMarshal.Cast<byte, float>(reference.Data);
        var actual = MemoryMarshal.Cast<byte, float>(item.Data);
        float maximum = 0;
        for (int i = 0; i < expected.Length; ++i)
        {
            float error = Math.Abs(expected[i] - actual[i]);
            if (!(error <= 5e-6f)) throw new InvalidDataException($"Weight element {i}: expected {expected[i]:R}, received {actual[i]:R}.");
            maximum = Math.Max(maximum, error);
        }
        return maximum;
    }

    private static FxTensor Pattern(int[] shape, int seed) => Data(shape,
        [.. Enumerable.Range(0, shape.Aggregate(1, (a, b) => a * b)).Select(i => ((i * seed + 3) % 17 - 8) * .0625f)]);

    private static FxTensor Data(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
