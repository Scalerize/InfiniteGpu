using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Exercise the int64 return path and private out tensors through a real FX graph,
/// then compare the selected indices with native PyTorch and a direct, first-match scan.</summary>
internal static class IndexReductionOracle
{
    internal const int Count = 100;
    internal const int OutputSignatures = 2;
    private enum Variant { Aten, Torch, Method, AtenOut, TorchOut }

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
            float.PositiveInfinity, float.NaN, float.NaN, float.NegativeInfinity,
            3, 3, -4, -4, 0f, -0f, 1, -1,
            float.NegativeInfinity, float.PositiveInfinity, 0, float.NaN,
            3, -2, -4, -4, 0f, -0f, 1, -1
        ];
        var input = new FxTensor(FxElementType.Float32, [2, 3, 4], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        int calls = 0, values = 0;
        foreach (bool maximum in new[] { true, false })
        foreach (int? axis in new int?[] { null, 0, 1, -1, -2 })
        foreach (bool keep in new[] { true, false })
        foreach (var variant in Enum.GetValues<Variant>())
            Compare(maximum, axis, keep, variant);
        if (calls != Count || values != 700) throw new InvalidDataException("A reduction case was skipped.");
        Console.Error.WriteLine($"PASS 4 ATen index reduction signatures, {calls} FX/IPC calls, " +
            $"{values} exact Int64 values vs PyTorch and independent first-index scan, including NaN and infinity.");

        void Compare(bool maximum, int? axis, bool keep, Variant variant)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var source = codec.Write(input);
            string name = maximum ? "argmax" : "argmin";
            var dim = axis.HasValue ? f.Integer(axis.Value) : f.Attr(f.Import("builtins"), "None");
            var retain = f.Boolean(keep);
            bool output = variant is Variant.AtenOut or Variant.TorchOut;
            nint node, y, destination = 0;
            Console.Error.WriteLine($"Checking {variant}.{name} dim={axis?.ToString() ?? "None"}, keepdim={keep}.");
            if (output)
            {
                var previous = f.Attr(f.Attr(aten, maximum ? "argmin" : "argmax"), "default");
                var tmp = f.Invoke(graph, "call_function", previous, f.Tuple([x, dim, retain]));
                destination = f.Call(previous, source, dim, retain);
                var target = variant == Variant.AtenOut ? f.Attr(f.Attr(aten, name), "out") : f.Attr(torch, name);
                var kwargs = f.Own(Api.PyDict_New());
                if (Api.PyDict_SetItemString(kwargs, "out", tmp) != 0) throw Frame.Failed();
                var written = f.Invoke(graph, "call_function", target, f.Tuple([x, dim, retain]), kwargs);
                var clone = f.Attr(f.Attr(aten, "clone"), "default");
                node = f.Invoke(graph, "call_function", clone, f.Tuple([written]));
                y = f.Invoke(f.CallNamed(target, source, ("dim", dim), ("keepdim", retain), ("out", destination)), "clone");
            }
            else
            {
                var target = variant switch
                {
                    Variant.Method => f.String(name),
                    Variant.Aten => f.Attr(f.Attr(aten, name), "default"),
                    _ => f.Attr(torch, name)
                };
                bool omitted = !axis.HasValue && !keep;
                var args = omitted ? f.Tuple([x]) : f.Tuple([x, dim, retain]);
                node = f.Invoke(graph, variant == Variant.Method ? "call_method" : "call_function", target, args);
                y = variant == Variant.Method
                    ? omitted ? f.Invoke(source, name) : f.Invoke(source, name, dim, retain)
                    : omitted ? f.Call(target, source) : f.Call(target, source, dim, retain);
            }
            f.Invoke(graph, "output", node);
            var plan = compiler.Read(f, calls, module);
            var call = plan.Region.Steps[output ? 1 : 0].Call;
            if (call == null || call.Name != name || call.Overload != (output ? "out" : "") ||
                !plan.TensorArguments.SequenceEqual([0]))
                throw new InvalidDataException("Incorrect reduction signature in FX.");
            var bound = FxBinding.ForExecution(plan.Region, [input], 1 << 20, false, default);
            var op = bound.Program.Steps[0];
            if (op.Operation is not IndexReduction { PreferNaN: true, SelectLast: false } reduction ||
                reduction.Axis != axis || reduction.KeepDimensions != keep ||
                !ReferenceEquals(call.Resolve(), op.Contract?.Schema) || bound.Program.Steps.Length != (output ? 2 : 1))
                throw new InvalidDataException("Incorrect reduction binding.");

            var expected = Scan(numbers, input.Shape, maximum, axis, keep);
            int budget = 2048;
            var native = codec.Read(y, ref budget);
            var actual = executor.Execute(plan.Region, [input], default).Single();
            var roundTrip = codec.Read(codec.Write(actual), ref budget);
            Check(native, "PyTorch");
            if (output) Check(codec.Read(destination, ref budget), "PyTorch out");
            Check(actual, "IPC");
            Check(roundTrip, "return to PyTorch");
            calls++;
            values += expected.Data.Length / sizeof(long);

            void Check(FxTensor result, string origin)
            {
                if (result.Type != expected.Type || !result.Shape.SequenceEqual(expected.Shape) ||
                    !result.Data.SequenceEqual(expected.Data))
                    throw new InvalidDataException($"Index mismatch from {origin} in {variant}.{name}.");
            }
        }
    }

    private static FxTensor Scan(float[] numbers, int[] shape, bool maximum, int? axis, bool keep)
    {
        int dim = axis.GetValueOrDefault();
        if (dim < 0) dim += shape.Length;
        int width = axis == null ? numbers.Length : shape[dim];
        int inner = axis == null ? 1 : shape.Skip(dim + 1).Aggregate(1, (a, b) => a * b);
        long[] indices = new long[numbers.Length / width];
        for (int i = 0; i < indices.Length; ++i)
        {
            int start = i / inner * width * inner + i % inner;
            float best = numbers[start];
            for (int j = 1; j < width; ++j)
            {
                float value = numbers[start + j * inner];
                if (!float.IsNaN(best) && (float.IsNaN(value) || (maximum ? value > best : value < best)))
                {
                    best = value;
                    indices[i] = j;
                }
            }
        }
        int[] dimensions = axis == null ? (keep ? [1, 1, 1] : []) :
            keep ? shape.Select((d, j) => j == dim ? 1 : d).ToArray() : shape.Where((_, j) => j != dim).ToArray();
        return new(FxElementType.Int64, dimensions, MemoryMarshal.AsBytes(indices.AsSpan()).ToArray());
    }
}
