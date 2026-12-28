using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Compare both outputs of a ranking operator across FX, native ATen and a C# reference.</summary>
internal static class TopKOracle
{
    internal const int Count = 42;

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
        float[] numbers =
        [
            float.PositiveInfinity, float.NaN, 0, float.NegativeInfinity,
            -3, 7, -4, 17, -2, 8, 1, -1,
            11, 5, 6, 9, -15, 21, 33, -19, 12, 14, 16, -24
        ];
        var input = new FxTensor(FxElementType.Float32, [2, 3, 4], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        int calls = 0, compared = 0;
        foreach (var name in new[] { "topk", "sort", "argsort" })
        foreach (var stable in new[] { false, true })
        foreach (var axis in new[] { 0, 1, -1 })
        foreach (bool descending in new[] { true, false })
        {
            if (stable && name == "topk") continue;
            Compare(name, stable, axis, descending);
        }
        foreach (var name in new[] { "sort", "topk" })
        foreach (var axis in new[] { 0, 1, -1 })
        foreach (bool descending in new[] { true, false })
            Compare(name, false, axis, descending, named: true);
        if (calls != Count) throw new InvalidDataException("A ranking case was skipped.");
        Console.Error.WriteLine($"PASS 5 ATen ranking signatures, {calls} FX/IPC calls, {compared} exact " +
            "values and indices vs PyTorch and independent rank ordering, including NaN and infinity.");

        void Compare(string name, bool stable, int axis, bool descending, bool named = false)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var source = codec.Write(input);
            int dim = axis < 0 ? axis + input.Shape.Length : axis;
            int width = input.Shape[dim];
            int k = name == "topk" ? width - 1 : width;
            var target = named ? f.Attr(torch, name) : f.Attr(f.Attr(aten, name), stable ? "stable" : "default");
            var arguments = new List<(string, nint)> { ("dim", f.Integer(axis)) };
            if (name == "topk")
            {
                arguments.Add(("k", f.Integer(k)));
                arguments.Add(("largest", f.Boolean(descending)));
            }
            else arguments.Add(("descending", f.Boolean(descending)));
            if (stable) arguments.Add(("stable", f.Boolean(true)));
            var kwargs = f.Own(Api.PyDict_New());
            foreach (var (key, value) in arguments)
                if (Api.PyDict_SetItemString(kwargs, key, value) != 0) throw Frame.Failed();

            Console.Error.WriteLine($"Checking {name} dim={axis}, stable={stable}, descending={descending}.");
            var native = f.CallNamed(target, source, arguments.ToArray());
            var node = f.Invoke(graph, "call_function", target, f.Tuple([x]), kwargs);
            bool pair = name != "argsort";
            var get = f.Attr(f.Import("operator"), "getitem");
            nint Port(int index) => named
                ? f.Invoke(graph, "call_function", f.Attr(f.Import("builtins"), "getattr"),
                    f.Tuple([node, f.String(index == 0 ? "values" : "indices")]))
                : f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(index)]));
            f.Invoke(graph, "output", pair ? f.Tuple([Port(0), Port(-1)]) : node);
            var plan = compiler.Read(f, calls, module);
            var bound = FxBinding.ForExecution(plan.Region, [input], 1 << 20, false, default);
            if (plan.TupleResult != pair || bound.Program.IsPairedIndex(1) != pair ||
                bound.Program.Steps[^1].Operation is not RankedSelection { Indices: true, NaNsHigh: true } ranking ||
                ranking.Count != k || ranking.Axis != axis || ranking.Largest != descending ||
                bound.Program.Steps.Any(step => step.Contract?.Schema?.Name != name))
                throw new InvalidDataException("Incorrect FX ranking projection.");
            var actual = executor.Execute(plan.Region, [input], default);
            var shape = input.Shape.ToArray();
            shape[dim] = k;
            int inner = shape.Skip(dim + 1).Aggregate(1, (a, b) => a * b);
            long[] indices = new long[numbers.Length / width * k];
            float[] values = new float[indices.Length];
            for (int i = 0; i < numbers.Length / width; i++)
            {
                int start = i / inner * width * inner + i % inner;
                double Key(int slot)
                {
                    float value = numbers[start + slot * inner];
                    return float.IsNaN(value) ? double.PositiveInfinity : float.IsPositiveInfinity(value) ? double.MaxValue : value;
                }
                var order = Enumerable.Range(0, width).OrderBy(j => descending ? -Key(j) : Key(j)).Take(k);
                int pos = i / inner * k * inner + i % inner;
                foreach (int j in order)
                {
                    indices[pos] = j;
                    values[pos] = numbers[start + j * inner];
                    pos += inner;
                }
            }

            int budget = 8192;
            if (pair) Check(0, FxElementType.Float32, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
            Check(pair ? 1 : 0, FxElementType.Int64, MemoryMarshal.AsBytes(indices.AsSpan()).ToArray());
            calls++;
            void Check(int port, FxElementType type, byte[] expected)
            {
                var reference = codec.Read(pair ? f.Item(native, port) : native, ref budget);
                var result = actual[port];
                if (reference.Type != type || result.Type != type || !shape.SequenceEqual(reference.Shape) ||
                    !shape.SequenceEqual(result.Shape) || !reference.Data.SequenceEqual(expected) ||
                    !result.Data.SequenceEqual(expected))
                    throw new InvalidDataException($"Rank mismatch on port {port} of {name}.");
                compared += indices.Length;
            }
        }
    }
}
