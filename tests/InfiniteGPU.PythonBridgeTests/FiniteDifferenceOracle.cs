using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class FiniteDifferenceOracle
{
    internal const int Calls = 14;

    private sealed record Case(FxTensor[] Inputs, AtenArguments Arguments, float[][] Expected);

    private static Case Sample(LibrarySchema schema, int order)
    {
        bool multi = schema.Overload.EndsWith("array", StringComparison.Ordinal);
        bool positions = schema.Inputs.Length == 2;
        bool individual = schema.Overload.StartsWith("scalarray", StringComparison.Ordinal);
        bool scalar = !individual && schema.Overload.StartsWith("scalar", StringComparison.Ordinal);
        int sx = individual || scalar ? 2 : 1, sy = individual ? -1 : scalar ? 2 : 1;
        float[] x = positions ? [0, 1, 3, 7] : [0, sx, 2 * sx, 3 * sx];
        float[] y = positions ? [-1, 1, 5] : [0, sy, 2 * sy];
        float[] z = new float[12], dx = new float[12], dy = new float[12];
        for (int i = 0; i < z.Length; i++)
        {
            int u = i % 4, v = i / 4;
            z[i] = x[u] * x[u] + 3f * y[v] * y[v];
            dx[i] = Slope(x, u);
            dy[i] = 3f * Slope(y, v);
        }

        var inputs = new List<FxTensor> { Float([3, 4], z) };
        if (positions)
        {
            inputs.Add(Float([4], x));
            if (multi) inputs.Add(Float([3], y));
        }
        var arguments = new List<AtenArgument> { new AtenInteger("edge_order", order) };
        if (multi) arguments.Add(new AtenIntegers("dim", [-1, 0]));
        else arguments.Add(new AtenInteger("dim", -1));
        if (scalar) arguments.Add(new AtenInteger("spacing", sx));
        if (individual) arguments.Add(new AtenIntegers("spacing", multi ? [sx, sy] : [sx]));
        return new([.. inputs], new([.. arguments]), multi ? [dx, dy] : [dx]);

        float Slope(float[] samples, int i) => order == 2 ? 2 * samples[i] :
            i == 0 ? samples[0] + samples[1] : i == samples.Length - 1 ? samples[^2] + samples[^1] : 2 * samples[i];
        static FxTensor Float(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }

    private static void Verify(float[][] expected, IReadOnlyList<FxTensor> actual)
    {
        if (actual.Count != expected.Length) throw new InvalidDataException("A derivative output was lost.");
        for (int port = 0; port < expected.Length; ++port)
        {
            var values = MemoryMarshal.Cast<byte, float>(actual[port].Data);
            if (actual[port].Type != FxElementType.Float32 || actual[port].Shape is not [3, 4] ||
                values.Length != expected[port].Length) throw new InvalidDataException("Invalid derivative dimensions.");
            for (int i = 0; i < values.Length; ++i)
                if (!(Math.Abs(values[i] - expected[port][i]) < 2e-5f))
                    throw new InvalidDataException($"Derivative mismatch at ({port},{i}), expected {expected[port][i]}, received {values[i]}.");
        }
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        foreach (int order in new[] { 1, 2 })
        {
            var sample = Sample(schema, order);
            int n = sample.Inputs.Length, count = sample.Expected.Length;
            var step = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload,
                [.. Enumerable.Range(0, n)], sample.Arguments));
            var graph = new FxRegion(0, n, step.PartitionResults(count), [.. Enumerable.Range(n, count)]);
            var result = new FxRegionExecutor(runtime, default, 1 << 20).Execute(graph, sample.Inputs, default);
            Verify(sample.Expected, result);
        }
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(scope.Attr(torch, "ops"), "aten"), "gradient");
        var compiler = new FxCompiler(scope, torch);
        var getItem = scope.Attr(scope.Import("operator"), "getitem");
        int calls = 0, values = 0;
        foreach (var id in AtenOperations.Signatures.Where(id => id.Name == "gradient").OrderBy(id => id.Overload, StringComparer.Ordinal))
        foreach (int order in new[] { 1, 2 })
        {
            using var f = new Frame();
            var schema = AtenOperations.Resolve(id.Name, id.Overload)!;
            var sample = Sample(schema, order);
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var symbols = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var tensors = sample.Inputs.Select(codec.Write).ToArray();
            var function = f.Attr(aten, id.Overload);

            nint Invoke(nint[] args, bool symbolic)
            {
                var kwargs = f.Own(Api.PyDict_New());
                if (args.Length > 1) Set("spacing", f.Tuple(args[1..]));
                foreach (var a in sample.Arguments.Values)
                    Set(a.Name, a switch
                    {
                        AtenInteger scalar => f.Integer((int)scalar.Value),
                        AtenIntegers list => f.Tuple([.. list.Values.Select(v => f.Integer((int)v))]),
                        _ => throw new InvalidDataException("Invalid derivative option.")
                    });
                var positional = f.Tuple([args[0]]);
                return symbolic ? f.Invoke(graph, "call_function", function, positional, kwargs)
                    : f.Own(Api.PyObject_Call(function, positional, kwargs));
                void Set(string key, nint value)
                {
                    if (Api.PyDict_SetItemString(kwargs, key, value) != 0) throw Frame.Failed();
                }
            }

            var expected = Invoke(tensors, false);
            var symbolic = Invoke(symbols, true);
            int budget = 8192, count = sample.Expected.Length;
            var reference = f.Items(expected, 8).Select(t => codec.Read(f.Invoke(t, "contiguous"), ref budget)).ToArray();
            Verify(sample.Expected, reference);
            nint[] parts = [.. Enumerable.Range(0, count).Select(i =>
                f.Invoke(graph, "call_function", getItem, f.Tuple([symbolic, f.Integer(i)])))];
            f.Invoke(graph, "output", f.Tuple(parts));
            var plan = compiler.Read(f, calls, module);
            if (plan.Region.Steps.Count != count || plan.Region.Steps.Any(s => !ReferenceEquals(schema, s.Call?.Resolve())))
                throw new InvalidDataException("A gradient list lost its source.");
            Verify(reference.Select(t => MemoryMarshal.Cast<byte, float>(t.Data).ToArray()).ToArray(),
                executor.Execute(plan.Region, sample.Inputs, default));
            calls++;
            values += count * 12;
        }
        if (calls != Calls) throw new InvalidDataException("Missing gradient overload.");
        Console.Error.WriteLine($"PASS {calls} FX gradient calls, {values} values checked against PyTorch and polynomial slopes (2e-5).");
    }
}
