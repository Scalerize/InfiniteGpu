using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ScalarOracle
{
    internal const int Cases = 279;

    private static IEnumerable<LibrarySchema> Schemas() =>
        AtenOperations.ScalarSignatures.OrderBy(pair => pair.Name, StringComparer.Ordinal)
            .ThenBy(pair => pair.Overload, StringComparer.Ordinal)
            .Select(pair => AtenOperations.Resolve(pair.Name, pair.Overload) ??
                throw new InvalidDataException("A scalar overload was not found."));

    internal static void Contracts()
    {
        int count = 0;
        if (ScalarDispatcher.ReturnValue(ScalarFunction.IntegerPower, new ScalarValue(25L)) != new ScalarValue(25d))
            throw new InvalidDataException("Incorrect Python box for integer power.");
        try
        {
            _ = ScalarDispatcher.ReturnValue(ScalarFunction.IntegerPower, new ScalarValue((1L << 55) + 1));
            throw new InvalidDataException("Lossy power conversion was not rejected.");
        }
        catch (NotSupportedException) { }
        var evidence = new SignatureEvidence();
        foreach (var schema in Schemas())
        {
            evidence.Verify(schema, () =>
            {
                var args = Sample(schema);
                var result = ScalarMath.Evaluate(AtenOperations.BindScalar(schema, args), args);
                if (AtenOperations.Kind(schema) != null || result.Second.HasValue != (schema.Outputs.Length == 2) ||
                    !Valid(result.First, schema.Outputs[0].Type) ||
                    result.Second is { } second && !Valid(second, schema.Outputs[1].Type))
                    throw new InvalidDataException($"Unexpected scalar result for {schema.Signature}.");
                evidence.Scalar(schema, args, result);
            });
            ++count;
        }
        if (count != Cases) throw new InvalidDataException("Incomplete numeric contract coverage.");
        evidence.Complete(nameof(ScalarOracle));
        Console.WriteLine($"PASS {evidence.CasesRun} typed, tensor-free ATen expressions on managed CPU.");

        static bool Valid(ScalarValue v, string type) => System.Numerics.Complex.IsFinite(v.Number) && type switch
        {
            "float" => v.Type == ScalarType.Float64,
            "bool" => v.Type == ScalarType.Bool,
            "int" => v.Type == ScalarType.Int64,
            "complex" => v.Type == ScalarType.Complex128,
            "number" => v.Type is ScalarType.Int64 or ScalarType.Float64 or ScalarType.Complex128,
            _ => false
        };
    }

    private static ScalarValue[] Sample(LibrarySchema schema) =>
        [.. schema.Attributes.Select((a, i) => a.Type switch
        {
            "bool" => new ScalarValue(i == 0),
            "int" => new ScalarValue(i != 0 ? 2L : schema.Name is "atanh" or "acos" or "asin" ? 0L : 5L),
            "complex" => new ScalarValue(new System.Numerics.Complex(i == 0 ? .625 : 1.75, i == 0 ? .25 : -.125)),
            "float" or "number" => new ScalarValue(i > 0 ? 2.5 : schema.Name == "acosh" ? 1.375 : .75),
            _ => throw new InvalidDataException("Unexpected numeric argument type.")
        })];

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
        int count = 0, values = 0;
        double max = 0;
        foreach (var schema in Schemas())
        {
            using var f = new Frame();
            var function = f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var args = Sample(schema).Select(x => ScalarDispatcher.Write(f, x)).ToArray();
            var native = f.Call(function, args);
            if (!compiler.Scalars.TryCall(f, function, f.Tuple(args), f.Own(Api.PyDict_New()), out var actual))
                throw new InvalidDataException($"Missing binding for {schema.Signature}.");
            bool pair = schema.Outputs.Length == 2;
            for (int i = 0; i < schema.Outputs.Length; ++i)
            {
                var wanted = compiler.Scalars.Read(f, pair ? f.Item(native, i) : native);
                var got = compiler.Scalars.Read(f, pair ? f.Item(actual, i) : actual);
                var error = (got.Number - wanted.Number).Magnitude;
                if (got.Type != wanted.Type || !(error <= 5e-14 * Math.Max(1, wanted.Number.Magnitude)) ||
                    got.Type is ScalarType.Int64 or ScalarType.Bool && got != wanted)
                    throw new InvalidDataException($"Mismatched {schema.Signature} port {i}: " +
                        $"{wanted.Type} {wanted.Number} versus {got.Type} {got.Number}.");
                max = Math.Max(max, error);
                values++;
            }
            count++;
        }
        if (count != Cases) throw new InvalidDataException("Incomplete scalar comparison.");

        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        var x = scope.Invoke(graph, "placeholder", scope.String("x"));
        var pairNode = Node(scope.Attr(scope.Attr(aten, "divmod"), "int"), scope.Integer(5), scope.Integer(2));
        var quotient = Node(scope.Attr(scope.Import("operator"), "getitem"), pairNode, scope.Integer(0));
        var total = Node(scope.Attr(scope.Attr(aten, "add"), "int"), quotient, scope.Integer(1));
        var product = Node(scope.Attr(torch, "mul"), x, total);
        scope.Invoke(graph, "output", product);
        var module = scope.Invoke(scope.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var plan = compiler.Read(scope, 0, module);
        if (plan.Region.Steps.Count != 1) throw new InvalidDataException("Unfolded numeric formula.");
        float[] data = [1, 0, -2.25f, 4];
        var input = new FxTensor(FxElementType.Float32, [4], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        var result = executor.Execute(plan.Region, [input], default).Single();
        if (!MemoryMarshal.Cast<byte, float>(result.Data).SequenceEqual(new float[] { 3, 0, -6.75f, 12 }))
            throw new InvalidDataException("Incorrect tensor result after scalar folding.");
        Console.Error.WriteLine($"PASS {count} exact overloads against PyTorch, {values} scalar outputs, " +
            $"max absolute error {max:G6}, one tensor-only FX call.");

        nint Node(nint target, params nint[] args) =>
            scope.Invoke(graph, "call_function", target, scope.Tuple(args));
    }
}
